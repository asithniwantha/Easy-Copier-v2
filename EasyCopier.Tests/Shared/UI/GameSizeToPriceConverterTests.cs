using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using Xunit;

namespace EasyCopier.Tests.Shared.UI;

public sealed class GameSizeToPriceConverterTests : IDisposable
{
    private const long Gibibyte = 1024L * 1024L * 1024L;

    public GameSizeToPriceConverterTests()
    {
        GameSizeToPriceConverter.ResetSnapshotForTests();
    }

    public void Dispose()
    {
        GameSizeToPriceConverter.ResetSnapshotForTests();
    }

    [Fact]
    public void UpdatePricingSnapshot_RefreshesFormattedPriceAndRaisesChangedEvent()
    {
        int notifications = 0;
        void Handler(object? _, EventArgs __) => notifications++;

        GameSizeToPriceConverter.PricingSettingsChanged += Handler;
        try
        {
            GameSizeToPriceConverter converter = new();

            GameSizeToPriceConverter.UpdatePricingSnapshot(new AppSettings
            {
                EnablePricing = true,
                PricePerGb = 10,
                CurrencySymbol = "$"
            });

            Assert.Equal("$50", converter.Convert(5 * Gibibyte, typeof(string), null!, string.Empty));
            Assert.Equal(1, notifications);

            GameSizeToPriceConverter.UpdatePricingSnapshot(new AppSettings
            {
                EnablePricing = false,
                PricePerGb = 10,
                CurrencySymbol = "$"
            });

            Assert.Equal(string.Empty, GameSizeToPriceConverter.FormatPriceForBytes(5 * Gibibyte));
            Assert.Equal(2, notifications);
        }
        finally
        {
            GameSizeToPriceConverter.PricingSettingsChanged -= Handler;
        }
    }
}

