using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Velopack;

namespace EasyCopier;

/// <summary>
/// Custom application entry point required to execute Velopack lifecycle hooks
/// before WinUI 3 initializes XAML.
/// </summary>
public static class Program
{
    private const string InstanceKey = "EasyCopier.MainInstance";

    /// <summary>Occurs (on a background thread) when another launch was redirected to this running instance.</summary>
    public static event EventHandler? SecondInstanceActivated;

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();

        if (!TryBecomeMainInstance())
        {
            return;
        }

        Application.Start(static _ =>
        {
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            App app = new();
            GC.KeepAlive(app);
        });
    }

    // Returns false when another instance already runs and the launch was handed over to it.
    private static bool TryBecomeMainInstance()
    {
        try
        {
            AppInstance mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (mainInstance.IsCurrent)
            {
                mainInstance.Activated += static (_, _) => SecondInstanceActivated?.Invoke(null, EventArgs.Empty);
                return true;
            }

            AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask()).GetAwaiter().GetResult();
            return false;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            // The first instance may run at a different integrity level (elevated); start normally rather than not at all.
            System.Diagnostics.Trace.TraceWarning("Single-instance check failed; starting a new instance: {0}", ex);
            return true;
        }
    }
}
