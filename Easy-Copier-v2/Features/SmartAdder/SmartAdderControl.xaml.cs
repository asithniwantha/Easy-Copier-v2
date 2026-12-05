using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EasyCopier.Features.SmartAdder;

/// <summary>
/// User control providing the SmartAdder grid overlay UI for interactive price calculation.
/// </summary>
public sealed partial class SmartAdderControl : UserControl
{
    /// <summary>
    /// Identifies the <see cref="ViewModel"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(SmartAdderViewModel),
            typeof(SmartAdderControl),
            new PropertyMetadata(null, OnViewModelChanged));

    /// <summary>
    /// Gets or sets the <see cref="SmartAdderViewModel"/> for this control.
    /// </summary>
    public SmartAdderViewModel? ViewModel
    {
        get => (SmartAdderViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SmartAdderControl"/> class.
    /// </summary>
    public SmartAdderControl()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            if (ViewModel is not null)
            {
                ViewModel.FocusRequested -= OnViewModelFocusRequested;
            }
        };
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SmartAdderControl control)
        {
            return;
        }

        if (e.OldValue is SmartAdderViewModel oldVm)
        {
            oldVm.FocusRequested -= control.OnViewModelFocusRequested;
        }

        if (e.NewValue is SmartAdderViewModel newVm)
        {
            control.DataContext = newVm;
            newVm.FocusRequested += control.OnViewModelFocusRequested;
        }
    }

    private void OnViewModelFocusRequested(object? sender, EventArgs e)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            TextBox? firstBox = FindFirstDescendant<TextBox>(CellsItemsControl);
            _ = firstBox?.Focus(FocusState.Keyboard);
        });
    }

    private static T? FindFirstDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindFirstDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}

