using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCopier.Shared.Platform;

namespace EasyCopier.Features.Settings.About;

/// <summary>
/// ViewModel backing the About dialog, presenting application version info, author details, and GitHub links.
/// </summary>
public sealed partial class AboutViewModel : CloseableViewModelBase, IDisposable
{
    private readonly IProcessService _processService;
    private readonly IClipboardService _clipboardService;
    private CancellationTokenSource? _copyResetCts;
    private bool _disposed;

    internal TimeSpan CopyResetDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Initializes a new instance of the <see cref="AboutViewModel"/> class.
    /// </summary>
    public AboutViewModel(IProcessService processService, IClipboardService clipboardService)
    {
        ArgumentNullException.ThrowIfNull(processService);
        ArgumentNullException.ThrowIfNull(clipboardService);

        _processService = processService;
        _clipboardService = clipboardService;
    }

    /// <summary>
    /// Gets the displayable application version string retrieved from assembly attributes.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "ViewModel properties are bound by instance references in XAML.")]
    public string AppVersion
    {
        get
        {
            string? version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;

            if (!string.IsNullOrEmpty(version))
            {
                int plusIndex = version.IndexOf('+', StringComparison.Ordinal);
                return plusIndex > 0 ? version[..plusIndex] : version;
            }

            Version? fallbackVersion = Assembly.GetExecutingAssembly().GetName().Version;
            return fallbackVersion is not null
                ? $"{fallbackVersion.Major}.{fallbackVersion.Minor}.{fallbackVersion.Build}"
                : "Unknown";
        }
    }

    /// <summary>
    /// Gets the developer/author information string.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "ViewModel properties are bound by instance references in XAML.")]
    public string DeveloperInfo => "Asith Niwantha";

    /// <summary>
    /// Gets or sets a value indicating whether version information was copied to the clipboard.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyButtonText))]
    [NotifyPropertyChangedFor(nameof(CopyButtonGlyph))]
    public partial bool IsCopied { get; set; } = false;

    /// <summary>Gets the localized copy button label reflecting clipboard copy feedback state.</summary>
    public string CopyButtonText => IsCopied ? "Copied!" : "Copy Version Details";

    /// <summary>Gets the icon glyph reflecting clipboard copy feedback state.</summary>
    public string CopyButtonGlyph => IsCopied ? "\uE73E" : "\uE8C8";

    [RelayCommand]
    private void OpenGitHubRepo()
    {
        _processService.OpenInExplorer("https://github.com/asithniwantha/Easy-Copier-v2");
    }

    [RelayCommand]
    private void OpenGitHubIssues()
    {
        _processService.OpenInExplorer("https://github.com/asithniwantha/Easy-Copier-v2/issues");
    }

    [RelayCommand]
    private void CopyVersionInfo()
    {
        try
        {
            _clipboardService.SetText($"Easy Copier v{AppVersion}\nOS: {Environment.OSVersion}\nRuntime: .NET {Environment.Version}");
            IsCopied = true;
            _ = ScheduleCopyResetAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or ReflectionTypeLoadException)
        {
            IsCopied = false;
        }
    }

    private async Task ScheduleCopyResetAsync()
    {
        CancellationTokenSource nextCts = new();
        CancellationTokenSource? previous = Interlocked.Exchange(ref _copyResetCts, nextCts);
        if (previous is not null)
        {
            try
            {
                await previous.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Ignored if previous timer already completed.
            }
        }

        try
        {
            await Task.Delay(CopyResetDelay, nextCts.Token);
            if (!nextCts.IsCancellationRequested && !_disposed)
            {
                IsCopied = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer copy action or disposed.
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _copyResetCts, null, nextCts);
            nextCts.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancellationTokenSource? cts = Interlocked.Exchange(ref _copyResetCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignored on teardown.
            }
        }
    }
}

