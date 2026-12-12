using EasyCopier.Features.Shell.Contracts;
using Xunit;

namespace EasyCopier.Tests.Features.Shell;

public sealed class LibraryCoverPresentationStateTests
{
    [Fact]
    public void RedundantSamePathAssignment_PreservesImageVisibleState()
    {
        LibraryCoverPresentationState state = new();

        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\game.jpg"));
        Assert.Equal(LibraryCoverVisualPhase.LoadingSkeleton, state.Phase);
        Assert.Equal(0.0, state.ImageOpacity);
        Assert.Equal(1.0, state.SkeletonOpacity);
        Assert.False(state.ShowFallbackIcon);

        state.OnImageOpened();
        Assert.Equal(LibraryCoverVisualPhase.ImageVisible, state.Phase);
        Assert.Equal(1.0, state.ImageOpacity);
        Assert.Equal(0.0, state.SkeletonOpacity);

        // WinUI 3 GridView layout often re-fires DataContextChanged for the same item/path.
        Assert.False(state.OnCoverPathAssigned(@"C:\Covers\game.jpg"));
        Assert.False(state.OnCoverPathAssigned(@"c:\covers\GAME.jpg"));
        state.ReconcileSourceAfterBind(hasImageSource: true, isAlreadyDecoded: false);

        Assert.Equal(LibraryCoverVisualPhase.ImageVisible, state.Phase);
        Assert.Equal(1.0, state.ImageOpacity);
        Assert.Equal(0.0, state.SkeletonOpacity);
        Assert.False(state.ShowFallbackIcon);
    }

    [Fact]
    public void RedundantSamePathAssignment_WhileStillLoading_StaysInLoadingSkeleton()
    {
        LibraryCoverPresentationState state = new();

        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\slow.jpg"));
        Assert.False(state.OnCoverPathAssigned(@"C:\Covers\slow.jpg"));
        state.ReconcileSourceAfterBind(hasImageSource: true, isAlreadyDecoded: false);

        Assert.Equal(LibraryCoverVisualPhase.LoadingSkeleton, state.Phase);
        Assert.Equal(0.0, state.ImageOpacity);
        Assert.Equal(1.0, state.SkeletonOpacity);
    }

    [Fact]
    public void ContainerRecycling_ToDifferentCoverPath_ResetsToLoadingSkeleton()
    {
        LibraryCoverPresentationState state = new();
        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\first.jpg"));
        state.OnImageOpened();
        Assert.Equal(LibraryCoverVisualPhase.ImageVisible, state.Phase);

        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\second.jpg"));
        Assert.Equal(LibraryCoverVisualPhase.LoadingSkeleton, state.Phase);
        Assert.Equal(0.0, state.ImageOpacity);
        Assert.Equal(1.0, state.SkeletonOpacity);
        Assert.False(state.ShowFallbackIcon);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NullOrBlankCoverPath_ShowsFallbackIcon(string? path)
    {
        LibraryCoverPresentationState state = new();
        _ = state.OnCoverPathAssigned(@"C:\Covers\first.jpg");
        state.OnImageOpened();

        Assert.True(state.OnCoverPathAssigned(path));
        Assert.Equal(LibraryCoverVisualPhase.FallbackIcon, state.Phase);
        Assert.Equal(0.0, state.ImageOpacity);
        Assert.Equal(0.0, state.SkeletonOpacity);
        Assert.True(state.ShowFallbackIcon);
    }

    [Fact]
    public void MissingSourceAfterBind_ShowsFallbackIconInsteadOfStuckSkeleton()
    {
        LibraryCoverPresentationState state = new();
        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\missing.jpg"));

        state.ReconcileSourceAfterBind(hasImageSource: false, isAlreadyDecoded: false);

        Assert.Equal(LibraryCoverVisualPhase.FallbackIcon, state.Phase);
        Assert.Equal(0.0, state.SkeletonOpacity);
        Assert.True(state.ShowFallbackIcon);
    }

    [Fact]
    public void AlreadyDecodedSourceAfterBind_TransitionsDirectlyToImageVisible()
    {
        LibraryCoverPresentationState state = new();
        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\cached.jpg"));

        state.ReconcileSourceAfterBind(hasImageSource: true, isAlreadyDecoded: true);

        Assert.Equal(LibraryCoverVisualPhase.ImageVisible, state.Phase);
        Assert.Equal(1.0, state.ImageOpacity);
        Assert.Equal(0.0, state.SkeletonOpacity);
    }

    [Fact]
    public void ImageFailed_ShowsFallbackIconAndHidesSkeleton()
    {
        LibraryCoverPresentationState state = new();
        Assert.True(state.OnCoverPathAssigned(@"C:\Covers\corrupt.jpg"));

        state.OnImageFailed();

        Assert.Equal(LibraryCoverVisualPhase.FallbackIcon, state.Phase);
        Assert.Equal(0.0, state.ImageOpacity);
        Assert.Equal(0.0, state.SkeletonOpacity);
        Assert.True(state.ShowFallbackIcon);
    }
}

