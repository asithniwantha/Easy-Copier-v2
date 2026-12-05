using System.Collections;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Settings;

/// <summary>
/// Reusable settings section for displaying, validating, adding, and removing library source folders.
/// </summary>
public sealed partial class SourceFoldersControl : UserControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(string), typeof(SourceFoldersControl), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SourceFoldersControl), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty EmptyTitleProperty = DependencyProperty.Register(
        nameof(EmptyTitle), typeof(string), typeof(SourceFoldersControl), new PropertyMetadata("No folders added yet"));

    public static readonly DependencyProperty EmptyIconGlyphProperty = DependencyProperty.Register(
        nameof(EmptyIconGlyph), typeof(string), typeof(SourceFoldersControl), new PropertyMetadata("\uE8F4"));

    public static readonly DependencyProperty CategoryParameterProperty = DependencyProperty.Register(
        nameof(CategoryParameter), typeof(string), typeof(SourceFoldersControl), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty AddButtonAutomationNameProperty = DependencyProperty.Register(
        nameof(AddButtonAutomationName), typeof(string), typeof(SourceFoldersControl), new PropertyMetadata("Add source folder"));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(SourceFoldersControl), new PropertyMetadata(null));

    public static readonly DependencyProperty HasNoFoldersProperty = DependencyProperty.Register(
        nameof(HasNoFolders), typeof(bool), typeof(SourceFoldersControl), new PropertyMetadata(false));

    public static readonly DependencyProperty AddCommandProperty = DependencyProperty.Register(
        nameof(AddCommand), typeof(ICommand), typeof(SourceFoldersControl), new PropertyMetadata(null));

    public static readonly DependencyProperty RemoveCommandProperty = DependencyProperty.Register(
        nameof(RemoveCommand), typeof(ICommand), typeof(SourceFoldersControl), new PropertyMetadata(null));

    /// <summary>Initializes a new instance of the <see cref="SourceFoldersControl"/> class.</summary>
    public SourceFoldersControl()
    {
        InitializeComponent();
    }

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public string EmptyTitle
    {
        get => (string)GetValue(EmptyTitleProperty);
        set => SetValue(EmptyTitleProperty, value);
    }

    public string EmptyIconGlyph
    {
        get => (string)GetValue(EmptyIconGlyphProperty);
        set => SetValue(EmptyIconGlyphProperty, value);
    }

    public string CategoryParameter
    {
        get => (string)GetValue(CategoryParameterProperty);
        set => SetValue(CategoryParameterProperty, value);
    }

    public string AddButtonAutomationName
    {
        get => (string)GetValue(AddButtonAutomationNameProperty);
        set => SetValue(AddButtonAutomationNameProperty, value);
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public bool HasNoFolders
    {
        get => (bool)GetValue(HasNoFoldersProperty);
        set => SetValue(HasNoFoldersProperty, value);
    }

    public ICommand? AddCommand
    {
        get => (ICommand?)GetValue(AddCommandProperty);
        set => SetValue(AddCommandProperty, value);
    }

    public ICommand? RemoveCommand
    {
        get => (ICommand?)GetValue(RemoveCommandProperty);
        set => SetValue(RemoveCommandProperty, value);
    }
}
