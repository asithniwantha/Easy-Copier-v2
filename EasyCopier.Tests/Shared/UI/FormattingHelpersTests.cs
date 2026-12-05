using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.UI.Helpers;
using Xunit;

namespace EasyCopier.Tests.Shared.UI;

public sealed class FormattingHelpersTests
{
    private const long Gibibyte = 1024L * 1024L * 1024L;

    [Theory]
    [InlineData(4, 100)]
    [InlineData(5, 100)]
    [InlineData(8, 200)]
    [InlineData(10, 200)]
    [InlineData(12, 300)]
    [InlineData(16, 400)]
    public void CalculatePrice_MapsSizeBucketsToTiers(int gigabytes, int expectedPrice)
    {
        var settings = new AppSettings();
        int price = FormattingHelpers.CalculatePrice(gigabytes * Gibibyte, settings);
        Assert.Equal(expectedPrice, price);
    }

    [Fact]
    public void FormatBytes_FormatsHumanReadableUnits()
    {
        Assert.Equal("512 B", FormattingHelpers.FormatBytes(512));
        Assert.Equal("1 KB", FormattingHelpers.FormatBytes(1024));
        Assert.Equal("2.5 GB", FormattingHelpers.FormatBytes((long)(2.5 * Gibibyte)));
    }

    [Fact]
    public void CalculatePrice_And_FormatPrice_RespectPricingSettingsAndCurrencySymbol()
    {
        AppSettings disabled = new() { EnablePricing = false, PricePerGb = 20, CurrencySymbol = "$" };
        Assert.Equal(0, FormattingHelpers.CalculatePrice(5 * Gibibyte, disabled));
        Assert.Equal(string.Empty, FormattingHelpers.FormatPrice(250, disabled));

        AppSettings perGb = new() { EnablePricing = true, PricePerGb = 15, CurrencySymbol = "$" };
        Assert.Equal(45, FormattingHelpers.CalculatePrice(3 * Gibibyte, perGb));
        Assert.Equal("$45", FormattingHelpers.FormatPrice(45, perGb));

        AppSettings prefixCurrency = new() { EnablePricing = true, CurrencySymbol = "EUR" };
        Assert.Equal("EUR 200", FormattingHelpers.FormatPrice(200, prefixCurrency));

        AppSettings defaultCurrency = new();
        Assert.Equal("Rs. 100", FormattingHelpers.FormatPrice(100, defaultCurrency));
    }

    [Fact]
    public void FormatEmptyLibraryMessage_ExplainsSearchCategoryAndMissingFolders()
    {
        Assert.Equal(
            "No games match \"Hades\".",
            FormattingHelpers.FormatEmptyLibraryMessage("games", "game", "Hades", hasConfiguredFolders: false));

        Assert.Equal(
            "No games match the selected category filter.",
            FormattingHelpers.FormatEmptyLibraryMessage("games", "game", string.Empty, hasConfiguredFolders: true, hasCategoryFilter: true));

        Assert.Equal(
            "No game folders configured. Add a game folder to scan your library.",
            FormattingHelpers.FormatEmptyLibraryMessage("games", "game", string.Empty, hasConfiguredFolders: false));

        Assert.Equal(
            "No games found in your configured game folders.",
            FormattingHelpers.FormatEmptyLibraryMessage("games", "game", string.Empty, hasConfiguredFolders: true));
    }
}

