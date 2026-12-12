namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Represents the visual loading phase of a library card cover slot.
/// </summary>
public enum LibraryCoverVisualPhase
{
    FallbackIcon,
    LoadingSkeleton,
    ImageVisible
}

/// <summary>
/// Tracks cover-image loading and fallback state independently of WinUI visual tree events so
/// redundant <c>DataContextChanged</c> notifications never reset an already-loaded cover back to an invisible state.
/// </summary>
public sealed class LibraryCoverPresentationState
{
    /// <summary>Gets the normalized cover image path currently associated with the card.</summary>
    public string? CurrentCoverPath { get; private set; }

    /// <summary>Gets the current visual phase of the cover slot.</summary>
    public LibraryCoverVisualPhase Phase { get; private set; } = LibraryCoverVisualPhase.FallbackIcon;

    /// <summary>Gets the target opacity for the cover <c>Image</c> element.</summary>
    public double ImageOpacity => Phase == LibraryCoverVisualPhase.ImageVisible ? 1.0 : 0.0;

    /// <summary>Gets the target opacity for the loading skeleton <c>Border</c>.</summary>
    public double SkeletonOpacity => Phase == LibraryCoverVisualPhase.LoadingSkeleton ? 1.0 : 0.0;

    /// <summary>Gets a value indicating whether the fallback glyph should be shown.</summary>
    public bool ShowFallbackIcon => Phase == LibraryCoverVisualPhase.FallbackIcon;

    /// <summary>
    /// Updates state when a card is bound to <paramref name="coverImagePath"/>.
    /// Returns <see langword="false"/> when the normalized path matches <see cref="CurrentCoverPath"/>,
    /// preserving any in-progress or completed image state across redundant container notifications.
    /// </summary>
    public bool OnCoverPathAssigned(string? coverImagePath)
    {
        string? normalized = string.IsNullOrWhiteSpace(coverImagePath) ? null : coverImagePath.Trim();
        if (string.Equals(CurrentCoverPath, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        CurrentCoverPath = normalized;
        Phase = normalized is null
            ? LibraryCoverVisualPhase.FallbackIcon
            : LibraryCoverVisualPhase.LoadingSkeleton;
        return true;
    }

    /// <summary>
    /// Reconciles the state immediately after bindings push <c>CoverImage.Source</c>, handling null
    /// sources (missing/unresolvable files) and already-decoded bitmap images.
    /// </summary>
    public void ReconcileSourceAfterBind(bool hasImageSource, bool isAlreadyDecoded)
    {
        if (CurrentCoverPath is null || !hasImageSource)
        {
            Phase = LibraryCoverVisualPhase.FallbackIcon;
            return;
        }

        if (isAlreadyDecoded)
        {
            Phase = LibraryCoverVisualPhase.ImageVisible;
        }
    }

    /// <summary>Transitions the cover slot to <see cref="LibraryCoverVisualPhase.ImageVisible"/> when decoding succeeds.</summary>
    public void OnImageOpened()
    {
        if (CurrentCoverPath is not null)
        {
            Phase = LibraryCoverVisualPhase.ImageVisible;
        }
    }

    /// <summary>Transitions the cover slot to <see cref="LibraryCoverVisualPhase.FallbackIcon"/> when decoding fails.</summary>
    public void OnImageFailed()
    {
        Phase = LibraryCoverVisualPhase.FallbackIcon;
    }
}

