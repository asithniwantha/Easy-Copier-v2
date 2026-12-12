using System.Runtime.InteropServices;
using EasyCopier.Shared.Platform;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace EasyCopier.Shared.Interop;

/// <summary>
/// Provides Win32 P/Invoke utilities and WinUI 3 AppWindow helpers for managing windows, modal dialog ownership, positioning, and sizing.
/// </summary>
public static partial class NativeWindowHelper
{
    private const int GWLP_HWNDPARENT = -8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint WM_SETICON = 0x0080;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const int SM_CXICON = 11;
    private const int SM_CYICON = 12;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const nint ICON_SMALL = 0;
    private const nint ICON_BIG = 1;

    private static readonly List<Window> ModalWindows = [];

    /// <summary>
    /// Gets the most recently opened modal window that is still open, or null when none exists.
    /// </summary>
    public static Window? TopModalWindow => ModalWindows.Count > 0 ? ModalWindows[^1] : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnableWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool bEnable);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetActiveWindow();

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetDpiForWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr SendMessage(IntPtr hWnd, uint msg, nint wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    /// <summary>
    /// Gets the handle (HWND) of the currently active window belonging to the running application process.
    /// </summary>
    /// <returns>The window handle <see cref="IntPtr"/>, or <see cref="IntPtr.Zero"/> if none is found or on non-Windows platforms.</returns>
    public static IntPtr GetActiveWindowHandle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        try
        {
            IntPtr foregroundWindow = GetForegroundWindow();
            if (foregroundWindow != IntPtr.Zero)
            {
                _ = GetWindowThreadProcessId(foregroundWindow, out uint processId);
                if (processId == Environment.ProcessId)
                {
                    return foregroundWindow;
                }
            }

            return GetActiveWindow();
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or NotSupportedException or TypeLoadException)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Sets the parent/owner window for a child window handle using Win32 <c>SetWindowLongPtr</c>.
    /// </summary>
    public static void SetOwner(IntPtr childHwnd, IntPtr ownerHwnd)
    {
        _ = IntPtr.Size == 8
            ? SetWindowLongPtr64(childHwnd, GWLP_HWNDPARENT, ownerHwnd)
            : SetWindowLong32(childHwnd, GWLP_HWNDPARENT, ownerHwnd.ToInt32());
    }

    /// <summary>
    /// Enables or disables input interaction for the specified window handle.
    /// </summary>
    public static void EnableWindowInput(IntPtr hwnd, bool enable)
    {
        _ = EnableWindow(hwnd, enable);
    }

    /// <summary>
    /// Centers a child window over its owner window on screen.
    /// </summary>
    public static void CenterWindow(IntPtr childHwnd, IntPtr ownerHwnd)
    {
        if (!GetWindowRect(ownerHwnd, out RECT ownerRect) || !GetWindowRect(childHwnd, out RECT selfRect))
        {
            return;
        }

        int ownerWidth = ownerRect.Right - ownerRect.Left;
        int ownerHeight = ownerRect.Bottom - ownerRect.Top;
        int selfWidth = selfRect.Right - selfRect.Left;
        int selfHeight = selfRect.Bottom - selfRect.Top;

        int x = ownerRect.Left + ((ownerWidth - selfWidth) / 2);
        int y = ownerRect.Top + ((ownerHeight - selfHeight) / 2);

        _ = SetWindowPos(childHwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER);
    }

    /// <summary>
    /// Brings the specified window handle to the foreground.
    /// </summary>
    public static void SetForeground(IntPtr hwnd)
    {
        _ = SetForegroundWindow(hwnd);
    }

    /// <summary>
    /// Hooks into the size changed events of a root element to dynamically resize the WinUI 3 application window.
    /// </summary>
    public static void EnableDynamicResizing(Window window, FrameworkElement rootElement, int minWidth = 960, int minHeight = 640)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(rootElement);

        void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            rootElement.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));

            int targetWidth = Math.Max(minWidth, (int)Math.Ceiling(rootElement.DesiredSize.Width));
            int targetHeight = Math.Max(minHeight, (int)Math.Ceiling(rootElement.DesiredSize.Height) + 40);

            nint hwnd = WindowNative.GetWindowHandle(window);
            WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

            if (appWindow != null && (appWindow.Size.Width != targetWidth || appWindow.Size.Height != targetHeight))
            {
                appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, targetHeight));
            }
        }

        void OnClosed(object sender, WindowEventArgs e)
        {
            rootElement.SizeChanged -= OnSizeChanged;
            window.Closed -= OnClosed;
        }

        rootElement.SizeChanged += OnSizeChanged;
        window.Closed += OnClosed;
    }

    /// <summary>
    /// Sets the minimum window size preferences taking high DPI display scaling into account.
    /// </summary>
    public static void SetMinimumSize(Window window, int minWidth, int minHeight)
    {
        ArgumentNullException.ThrowIfNull(window);

        nint hwnd = WindowNative.GetWindowHandle(window);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

        if (appWindow?.Presenter is OverlappedPresenter presenter)
        {
            double scale = GetRasterizationScale(hwnd);
            presenter.PreferredMinimumWidth = (int)Math.Round(minWidth * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(minHeight * scale);
        }
    }

    private static double GetRasterizationScale(nint hwnd)
    {
        const int defaultDpi = 96;
        uint dpi = GetDpiForWindow(hwnd);
        return dpi <= 0 ? 1.0 : dpi / (double)defaultDpi;
    }

    /// <summary>
    /// Initializes standard window parameters including window dimensions and default window icon.
    /// </summary>
    public static void InitializeWindow(Window window, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(window);

        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

        if (appWindow != null)
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                appWindow.SetIcon(iconPath);
                ApplyWindowIcons(window, hwnd, iconPath);
            }

            appWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
        }
    }

    /// <summary>
    /// AppWindow.SetIcon assigns one HICON to every slot, so the taskbar and title bar rescale it.
    /// Loading the best-fitting .ico frame for each slot at the window DPI keeps both crisp.
    /// </summary>
    private static void ApplyWindowIcons(Window window, IntPtr hwnd, string iconPath)
    {
        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0)
        {
            dpi = 96;
        }

        IntPtr bigIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, GetSystemMetricsForDpi(SM_CXICON, dpi), GetSystemMetricsForDpi(SM_CYICON, dpi), LR_LOADFROMFILE);
        IntPtr smallIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, GetSystemMetricsForDpi(SM_CXSMICON, dpi), GetSystemMetricsForDpi(SM_CYSMICON, dpi), LR_LOADFROMFILE);

        if (bigIcon == IntPtr.Zero && smallIcon == IntPtr.Zero)
        {
            return;
        }

        if (bigIcon != IntPtr.Zero)
        {
            _ = SendMessage(hwnd, WM_SETICON, ICON_BIG, bigIcon);
        }

        if (smallIcon != IntPtr.Zero)
        {
            _ = SendMessage(hwnd, WM_SETICON, ICON_SMALL, smallIcon);
        }

        window.Closed += (_, _) =>
        {
            if (bigIcon != IntPtr.Zero)
            {
                _ = DestroyIcon(bigIcon);
            }

            if (smallIcon != IntPtr.Zero)
            {
                _ = DestroyIcon(smallIcon);
            }
        };
    }

    /// <summary>
    /// Anchors a secondary child window's HWND owner to <paramref name="ownerWindow"/> when both handles are valid.
    /// </summary>
    public static void EnsureOwner(Window childWindow, Window? ownerWindow)
    {
        ArgumentNullException.ThrowIfNull(childWindow);
        if (ownerWindow == null)
        {
            return;
        }

        IntPtr childHwnd = WindowNative.GetWindowHandle(childWindow);
        IntPtr ownerHwnd = WindowNative.GetWindowHandle(ownerWindow);
        if (childHwnd != IntPtr.Zero && ownerHwnd != IntPtr.Zero)
        {
            SetOwner(childHwnd, ownerHwnd);
        }
    }

    /// <summary>
    /// Configures and shows a child window modally with respect to an owner window.
    /// </summary>
    public static void ShowAsModal(Window childWindow, Window? ownerWindow)
    {
        ArgumentNullException.ThrowIfNull(childWindow);

        IntPtr childHwnd = WindowNative.GetWindowHandle(childWindow);
        IntPtr ownerHwnd = ownerWindow != null ? WindowNative.GetWindowHandle(ownerWindow) : IntPtr.Zero;

        if (ownerHwnd != IntPtr.Zero)
        {
            SetOwner(childHwnd, ownerHwnd);
            EnableWindowInput(ownerHwnd, false);
            CenterWindow(childHwnd, ownerHwnd);
        }
    }

    /// <summary>
    /// Re-enables input interaction and restores foreground focus for an owner window after a modal window closes.
    /// </summary>
    public static void RestoreOwnerInput(Window? ownerWindow)
    {
        IntPtr ownerHwnd = ownerWindow != null ? WindowNative.GetWindowHandle(ownerWindow) : IntPtr.Zero;
        if (ownerHwnd != IntPtr.Zero)
        {
            EnableWindowInput(ownerHwnd, true);
            SetForeground(ownerHwnd);
        }
    }

    /// <summary>
    /// Centralized helper method to initialize a modal dialog window, setting data context, dimensions, modality ownership, and close cleanup callbacks.
    /// </summary>
    public static void InitializeModalWindow(Window window, Window owner, object viewModel, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(owner);

        if (window.Content is FrameworkElement fe)
        {
            fe.DataContext = viewModel;
        }

        InitializeWindow(window, width, height);
        window.SystemBackdrop ??= new MicaBackdrop();
        ShowAsModal(window, owner);
        ModalWindows.Add(window);

        EventHandler? closeHandler = null;
        if (viewModel is ICloseableViewModel closeable)
        {
            closeHandler = (s, e) => window.Close();
            closeable.CloseRequested += closeHandler;
        }

        window.Closed += (s, args) =>
        {
            _ = ModalWindows.Remove(window);

            if (closeHandler != null && viewModel is ICloseableViewModel closeableVm)
            {
                closeableVm.CloseRequested -= closeHandler;
            }

            RestoreOwnerInput(owner);
            if (s is Window w)
            {
                w.Content = null;
            }
        };
    }
}

