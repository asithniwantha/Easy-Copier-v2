using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCopier.Features.SmartAdder.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.SmartAdder;

/// <summary>
/// ViewModel that drives the SmartAdder calculator panel for computing sequential totals and recording history.
/// </summary>
public sealed partial class SmartAdderViewModel : ObservableObject
{
    private readonly IWindowService _windowService;
    private readonly ISmartAdderHistoryService _smartAdderHistoryService;
    private readonly ILogger<SmartAdderViewModel> _logger;
    private List<string>? _undoCellValues;

    /// <summary>Raised when the SmartAdder input list should receive keyboard focus.</summary>
    public event EventHandler? FocusRequested;

    /// <summary>
    /// Gets or sets the total sum computed from all numeric input cells.
    /// </summary>
    [ObservableProperty]
    public partial double TotalSum { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the pointer is hovering over the SmartAdder UI.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelVisible))]
    public partial bool IsHovering { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an input field in the cell list currently holds focus.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelVisible))]
    public partial bool IsListFocused { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user pinned SmartAdder to stay open regardless of hover/focus.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelVisible))]
    public partial bool IsPinnedOpen { get; set; }

    /// <summary>
    /// Gets a value indicating whether an accidentally cleared cell list can be restored.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoClearCommand))]
    public partial bool CanUndoClear { get; set; }

    /// <summary>
    /// Gets a value indicating whether the SmartAdder panel should remain visible based on pin, hover, or focus state.
    /// </summary>
    public bool IsPanelVisible => IsPinnedOpen || IsHovering || IsListFocused;

    /// <summary>
    /// Gets the collection of dynamic numeric input cells.
    /// </summary>
    public ObservableCollection<NumberCell> Cells { get; } = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="SmartAdderViewModel"/> class.
    /// </summary>
    /// <param name="windowService">The service for managing application window presentation.</param>
    /// <param name="smartAdderHistoryService">The service for persisting calculation history records.</param>
    /// <param name="logger">The logger instance for operation warnings and errors.</param>
    public SmartAdderViewModel(
        IWindowService windowService,
        ISmartAdderHistoryService smartAdderHistoryService,
        ILogger<SmartAdderViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(windowService);
        ArgumentNullException.ThrowIfNull(smartAdderHistoryService);
        ArgumentNullException.ThrowIfNull(logger);

        _windowService = windowService;
        _smartAdderHistoryService = smartAdderHistoryService;
        _logger = logger;

        AddNewCell();
    }

    private void AddNewCell()
    {
        NumberCell cell = new();
        cell.PropertyChanged += Cell_PropertyChanged;
        Cells.Add(cell);
    }

    private void Cell_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NumberCell.InputValue))
        {
            return;
        }

        EnsureOneEmptyBottomCell();
        RecalculateTotal();
    }

    private void EnsureOneEmptyBottomCell()
    {
        while (Cells.Count > 1 &&
               string.IsNullOrWhiteSpace(Cells[^1].InputValue) &&
               string.IsNullOrWhiteSpace(Cells[^2].InputValue))
        {
            NumberCell last = Cells[^1];
            last.PropertyChanged -= Cell_PropertyChanged;
            Cells.RemoveAt(Cells.Count - 1);
        }

        if (Cells.Count == 0 || !string.IsNullOrWhiteSpace(Cells[^1].InputValue))
        {
            AddNewCell();
        }
    }

    private void RecalculateTotal()
    {
        double sum = 0;
        foreach (NumberCell cell in Cells)
        {
            if (cell.TryGetNumericValue(out double val))
            {
                sum += val;
            }
        }

        TotalSum = sum;
    }

    /// <summary>
    /// Deletes the specified cell from the collection and updates the calculation total.
    /// </summary>
    /// <param name="cell">The <see cref="NumberCell"/> instance to remove.</param>
    [RelayCommand]
    public void DeleteCell(NumberCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        int index = Cells.IndexOf(cell);
        if (index < 0)
        {
            return;
        }

        if (Cells.Count == 1)
        {
            cell.InputValue = string.Empty;
            return;
        }

        cell.PropertyChanged -= Cell_PropertyChanged;
        Cells.RemoveAt(index);

        EnsureOneEmptyBottomCell();
        RecalculateTotal();
    }

    /// <summary>
    /// Toggles pinned visibility and requests focus when opening via keyboard shortcut.
    /// </summary>
    [RelayCommand]
    private void ToggleOpen()
    {
        if (IsPinnedOpen)
        {
            IsPinnedOpen = false;
            IsHovering = false;
            IsListFocused = false;
            return;
        }

        IsPinnedOpen = true;
        FocusRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Opens the SmartAdder calculation history dialog window.
    /// </summary>
    [RelayCommand]
    private void OpenHistory()
    {
        _windowService.ShowWindow(AppWindowKind.SmartAdderHistory);
    }

    /// <summary>
    /// Restores the cell values captured prior to the most recent <see cref="ClearAllAsync"/> action.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUndoClear))]
    private void UndoClear()
    {
        if (_undoCellValues is null || _undoCellValues.Count == 0)
        {
            return;
        }

        foreach (NumberCell cell in Cells)
        {
            cell.PropertyChanged -= Cell_PropertyChanged;
        }

        Cells.Clear();
        foreach (string value in _undoCellValues)
        {
            NumberCell restored = new() { InputValue = value };
            restored.PropertyChanged += Cell_PropertyChanged;
            Cells.Add(restored);
        }

        _undoCellValues = null;
        CanUndoClear = false;
        EnsureOneEmptyBottomCell();
        RecalculateTotal();
    }

    /// <summary>
    /// Asynchronously logs the current valid entry list to history storage and resets all cells.
    /// </summary>
    /// <returns>A task representing the asynchronous clear and history recording operation.</returns>
    [RelayCommand]
    private async Task ClearAllAsync()
    {
        List<string> snapshot = Cells
            .Select(c => c.InputValue)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();

        try
        {
            List<double> parsedValues = [];
            foreach (NumberCell cell in Cells)
            {
                if (cell.TryGetNumericValue(out double val))
                {
                    parsedValues.Add(val);
                }
            }

            if (parsedValues.Count > 0)
            {
                SmartAdderHistoryRecord record = new()
                {
                    Timestamp = DateTime.UtcNow,
                    EntriesJson = JsonSerializer.Serialize(parsedValues),
                    TotalSum = TotalSum
                };
                await _smartAdderHistoryService.AddRecordAsync(record);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or JsonException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogError(ex, "Failed to log SmartAdder history before clearing.");
        }

        foreach (NumberCell cell in Cells)
        {
            cell.PropertyChanged -= Cell_PropertyChanged;
        }

        Cells.Clear();
        TotalSum = 0;

        AddNewCell();

        _undoCellValues = snapshot.Count > 0 ? snapshot : null;
        CanUndoClear = _undoCellValues is not null;
    }
}

