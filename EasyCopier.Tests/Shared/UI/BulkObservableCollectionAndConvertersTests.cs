using System.Collections.Specialized;
using EasyCopier.Features.History;
using EasyCopier.Features.Shell;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.UI.Converters;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Xunit;

namespace EasyCopier.Tests.Shared.UI;

public sealed class BulkObservableCollectionAndConvertersTests
{
    [Fact]
    public void BulkObservableCollection_ReplaceAndAddRange_EmitSingleResetEach()
    {
        BulkObservableCollection<string> items = [];
        List<NotifyCollectionChangedAction> actions = [];
        items.CollectionChanged += (_, e) => actions.Add(e.Action);

        items.AddRange(["A", "B"]);
        items.ReplaceRange(["C", "D", "E"]);

        Assert.Equal(["C", "D", "E"], items);
        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void SharedAndSliceConverters_ConvertAndGuardConvertBack()
    {
        BoolToVisibilityConverter boolToVis = new();
        Assert.Equal(Visibility.Visible, boolToVis.Convert(true, typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Collapsed, boolToVis.Convert(false, typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Collapsed, boolToVis.Convert(true, typeof(Visibility), "Invert", string.Empty));
        Assert.Equal(Visibility.Visible, boolToVis.Convert(false, typeof(Visibility), "Invert", string.Empty));
        Assert.Throws<NotImplementedException>(() => boolToVis.ConvertBack(Visibility.Visible, typeof(bool), null!, string.Empty));

        BytesToSizeConverter bytesToSize = new();
        Assert.Equal("1 KB", bytesToSize.Convert(1024L, typeof(string), null!, string.Empty));
        Assert.Equal("0 B", bytesToSize.Convert("bad", typeof(string), null!, string.Empty));
        Assert.Throws<NotImplementedException>(() => bytesToSize.ConvertBack("1 KB", typeof(long), null!, string.Empty));

        SortDirectionGlyphConverter glyphConv = new();
        Assert.Equal("\uE70E", glyphConv.Convert(true, typeof(string), null!, string.Empty));
        Assert.Equal("\uE70D", glyphConv.Convert(false, typeof(string), null!, string.Empty));
        Assert.Throws<NotImplementedException>(() => glyphConv.ConvertBack("\uE70E", typeof(bool), null!, string.Empty));

        SortDirectionToolTipConverter tooltipConv = new();
        Assert.Equal("Ascending", tooltipConv.Convert(true, typeof(string), null!, string.Empty));
        Assert.Equal("Descending", tooltipConv.Convert(false, typeof(string), null!, string.Empty));
        Assert.Throws<NotImplementedException>(() => tooltipConv.ConvertBack("Ascending", typeof(bool), null!, string.Empty));

        SeverityToInfoBarSeverityConverter severityConv = new();
        Assert.Equal(InfoBarSeverity.Success, severityConv.Convert(ValidationSeverity.Success, typeof(InfoBarSeverity), null!, string.Empty));
        Assert.Equal(InfoBarSeverity.Error, severityConv.Convert(ValidationSeverity.Error, typeof(InfoBarSeverity), null!, string.Empty));
        Assert.Equal(InfoBarSeverity.Warning, severityConv.Convert(ValidationSeverity.Warning, typeof(InfoBarSeverity), null!, string.Empty));
        Assert.Equal(InfoBarSeverity.Informational, severityConv.Convert(ValidationSeverity.Info, typeof(InfoBarSeverity), null!, string.Empty));
        Assert.Throws<NotImplementedException>(() => severityConv.ConvertBack(InfoBarSeverity.Success, typeof(ValidationSeverity), null!, string.Empty));

        NullToVisibilityConverter nullToVis = new();
        Assert.Equal(Visibility.Collapsed, nullToVis.Convert(null!, typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Visible, nullToVis.Convert("value", typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Visible, nullToVis.Convert(null!, typeof(Visibility), "Invert", string.Empty));
        Assert.Equal(Visibility.Collapsed, nullToVis.Convert("value", typeof(Visibility), "Invert", string.Empty));
        Assert.Throws<NotImplementedException>(() => nullToVis.ConvertBack(Visibility.Visible, typeof(object), null!, string.Empty));
    }
}

