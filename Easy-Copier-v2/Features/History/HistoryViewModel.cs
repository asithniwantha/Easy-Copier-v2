using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.History.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.History;

/// <summary>
/// Specifies predefined date filtering options for file copy history records.
/// </summary>
public enum DateFilter
{
    Today,
    Last7Days,
    ThisMonth,
    Custom
}

/// <summary>
/// Specifies tri-fold outcome status filtering options for file copy history records.
/// </summary>
public enum StatusFilter
{
    All,
    Completed,
    Failed,
    Skipped,
    Cancelled
}

/// <summary>
/// ViewModel for managing file transfer history records, filtering options, aggregated statistics,
/// spatial reporting density, and CSV exports.
/// </summary>
public partial class HistoryViewModel
    : ObservableRecipient,
      ICloseableViewModel,
      IRecipient<TransferBatchCompletedMessage>,
      IRecipient<SettingsChangedMessage>
{
    private readonly ICopyHistoryService _copyHistoryService;
    private readonly IReportService _reportService;
    private readonly IFilePickerService _filePickerService;
    private readonly IHistoryAnalysisService _historyAnalysisService;
    private readonly IDispatcherService _dispatcherService;
    private readonly IClipboardService? _clipboardService;
    private readonly IProcessService? _processService;
    private readonly ISettingsService? _settingsService;
    private readonly ILogger<HistoryViewModel>? _logger;

    private bool _isInitialized;
    private int _drawerSelectionVersion;
    private bool _isSyncingStatusChip;

    /// <inheritdoc />
    public event EventHandler? CloseRequested;

    /// <inheritdoc />
    public void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    public const string FilterToday = "Today";
    public const string FilterLast7Days = "Last 7 Days";
    public const string FilterThisMonth = "This Month";
    public const string FilterAllTime = "All Time";

    public const string StatusAll = "All";
    public const string StatusCompleted = "Completed";
    public const string StatusFailed = "Failed";
    public const string StatusSkipped = "Skipped";
    public const string StatusCancelled = "Cancelled";

    private static readonly string[] DefaultDateFilterStrings = [FilterToday, FilterLast7Days, FilterThisMonth, FilterAllTime];
    private static readonly string[] DefaultStatusFilterStrings = [StatusAll, StatusCompleted, StatusFailed, StatusSkipped, StatusCancelled];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedTotalRevenue))]
    public partial HistoryStats SelectedFilterStats { get; set; } = new(0, 0, 0, 0, "0%");

    [ObservableProperty]
    public partial ObservableCollection<CopyHistoryRecord> Records { get; set; } = new BulkObservableCollection<CopyHistoryRecord>();

    [ObservableProperty]
    public partial CopyHistoryRecord? SelectedRecord { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFilters))]
    [NotifyPropertyChangedFor(nameof(EmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyStateSubtitle))]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string HeaderSubtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasNoRecords { get; set; }

    [ObservableProperty]
    public partial string LastUpdatedText { get; set; } = "\u2014";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DensityLabel))]
    public partial bool IsCompactDensity { get; set; }

    /// <summary>Gets the active row density label for the UI toggle button.</summary>
    public string DensityLabel => IsCompactDensity ? "Compact" : "Comfortable";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedTotalRevenue))]
    public partial string CurrencySymbol { get; set; } = "Rs.";

    [ObservableProperty]
    public partial bool IsPricingEnabled { get; set; } = true;

    /// <summary>Gets the formatted revenue total using the configured currency symbol.</summary>
    public string FormattedTotalRevenue => FormattingHelpers.FormatPrice(
        SelectedFilterStats.TotalAmount,
        new AppSettings { EnablePricing = true, CurrencySymbol = CurrencySymbol });

    public IReadOnlyList<DateFilter> AvailableDateFilters { get; } = Enum.GetValues<DateFilter>();
    public IReadOnlyList<StatusFilter> AvailableStatusFilters { get; } = Enum.GetValues<StatusFilter>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFilters))]
    [NotifyPropertyChangedFor(nameof(EmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyStateSubtitle))]
    public partial DateFilter SelectedDateFilter { get; set; } = DateFilter.Today;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveFilters))]
    [NotifyPropertyChangedFor(nameof(EmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyStateSubtitle))]
    public partial StatusFilter SelectedStatusFilter { get; set; } = StatusFilter.All;

    [ObservableProperty]
    public partial ObservableCollection<string> AvailableDateFilterStrings { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<string> AvailableStatusFilterStrings { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTodayPreset))]
    [NotifyPropertyChangedFor(nameof(IsLast7DaysPreset))]
    [NotifyPropertyChangedFor(nameof(IsThisMonthPreset))]
    [NotifyPropertyChangedFor(nameof(IsAllTimePreset))]
    public partial string SelectedDateFilterString { get; set; }

    [ObservableProperty]
    public partial string SelectedStatusFilterString { get; set; }

    [ObservableProperty]
    public partial bool IsFailedOnlyFilter { get; set; }

    /// <summary>Gets whether the Today date preset is selected.</summary>
    public bool IsTodayPreset => SelectedDateFilterString == FilterToday;

    /// <summary>Gets whether the Last 7 Days date preset is selected.</summary>
    public bool IsLast7DaysPreset => SelectedDateFilterString == FilterLast7Days;

    /// <summary>Gets whether the This Month date preset is selected.</summary>
    public bool IsThisMonthPreset => SelectedDateFilterString == FilterThisMonth;

    /// <summary>Gets whether the All Time date preset is selected.</summary>
    public bool IsAllTimePreset => SelectedDateFilterString == FilterAllTime;

    /// <summary>Gets whether any non-default search or filter is active.</summary>
    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchQuery)
        || SelectedStatusFilter != StatusFilter.All
        || SelectedDateFilter != DateFilter.Custom;

    /// <summary>Gets the primary empty-state title depending on whether filters are active.</summary>
    public string EmptyStateTitle => HasActiveFilters
        ? "No transfers match your filters"
        : "No transfer history yet";

    /// <summary>Gets the supporting empty-state description.</summary>
    public string EmptyStateSubtitle => HasActiveFilters
        ? "Try clearing filters or widening the selected date range."
        : "Completed, failed, skipped, and cancelled transfers will appear here.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusSortGlyph))]
    [NotifyPropertyChangedFor(nameof(NameSortGlyph))]
    [NotifyPropertyChangedFor(nameof(SizeSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PriceSortGlyph))]
    [NotifyPropertyChangedFor(nameof(DurationSortGlyph))]
    public partial HistorySortColumn SortColumn { get; set; } = HistorySortColumn.Timestamp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusSortGlyph))]
    [NotifyPropertyChangedFor(nameof(NameSortGlyph))]
    [NotifyPropertyChangedFor(nameof(SizeSortGlyph))]
    [NotifyPropertyChangedFor(nameof(PriceSortGlyph))]
    [NotifyPropertyChangedFor(nameof(DurationSortGlyph))]
    public partial bool SortDescending { get; set; } = true;

    public string StatusSortGlyph => GetSortGlyph(HistorySortColumn.Status);
    public string NameSortGlyph => GetSortGlyph(HistorySortColumn.GameName);
    public string SizeSortGlyph => GetSortGlyph(HistorySortColumn.BytesTransferred);
    public string PriceSortGlyph => GetSortGlyph(HistorySortColumn.Amount);
    public string DurationSortGlyph => GetSortGlyph(HistorySortColumn.DurationMs);

    private string GetSortGlyph(HistorySortColumn column)
    {
        if (SortColumn != column)
        {
            return string.Empty;
        }

        return SortDescending ? "\u25BC" : "\u25B2";
    }

    [ObservableProperty]
    public partial string DailyChartSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int CurrentPage { get; set; } = 1;

    [ObservableProperty]
    public partial int TotalPages { get; set; } = 1;

    [ObservableProperty]
    public partial int TotalRecordCount { get; set; }

    [ObservableProperty]
    public partial int PageSize { get; set; } = 50;

    [ObservableProperty]
    public partial bool HasNextPage { get; set; }

    [ObservableProperty]
    public partial bool HasPreviousPage { get; set; }

    [ObservableProperty]
    public partial string PaginationSummaryText { get; set; } = "Page 1 of 1";

    [ObservableProperty]
    public partial string TotalRecordSummaryText { get; set; } = "0 transfers found";

    public IReadOnlyList<int> AvailablePageSizes { get; } = (int[])[25, 50, 100, 200];

    [ObservableProperty]
    public partial int SelectedPageSize { get; set; } = 50;

    [ObservableProperty]
    public partial bool IsDrawerOpen { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<string> SelectedRecordSubFiles { get; set; } = [];

    public IReadOnlyList<string> DashboardRangeOptions { get; } = (string[])["Last 7 Days", "Last 30 Days", "Last 90 Days"];

    [ObservableProperty]
    public partial string SelectedDashboardRange { get; set; } = "Last 7 Days";

    [ObservableProperty]
    public partial DashboardStats? Dashboard { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<PeriodTotal> DailyTotals { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<PeriodTotal> WeeklyTotals { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<TopCopiedItem> TopItems { get; set; } = [];

    [ObservableProperty]
    public partial string FailureRateText { get; set; } = "0%";

    [ObservableProperty]
    public partial bool IsDashboardVisible { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryViewModel"/> class.
    /// </summary>
    public HistoryViewModel(
        ICopyHistoryService copyHistoryService,
        IReportService reportService,
        IFilePickerService filePickerService,
        IHistoryAnalysisService historyAnalysisService,
        IDispatcherService dispatcherService,
        IMessenger messenger,
        ILogger<HistoryViewModel>? logger = null,
        IClipboardService? clipboardService = null,
        IProcessService? processService = null,
        ISettingsService? settingsService = null)
        : base(messenger)
    {
        _copyHistoryService = copyHistoryService ?? throw new ArgumentNullException(nameof(copyHistoryService));
        _reportService = reportService ?? throw new ArgumentNullException(nameof(reportService));
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _historyAnalysisService = historyAnalysisService ?? throw new ArgumentNullException(nameof(historyAnalysisService));
        _dispatcherService = dispatcherService ?? throw new ArgumentNullException(nameof(dispatcherService));
        _logger = logger;
        _clipboardService = clipboardService;
        _processService = processService;
        _settingsService = settingsService;

        ApplySettingsSnapshot();

        AvailableDateFilterStrings = [.. DefaultDateFilterStrings];
        AvailableStatusFilterStrings = [.. DefaultStatusFilterStrings];
        SelectedDateFilterString = FilterToday;
        SelectedStatusFilterString = StatusAll;
    }

    protected override void OnActivated()
    {
        Messenger.Register<TransferBatchCompletedMessage>(this);
        Messenger.Register<SettingsChangedMessage>(this);
        _copyHistoryService.HistoryChanged += OnServiceHistoryChanged;
    }

    protected override void OnDeactivated()
    {
        _copyHistoryService.HistoryChanged -= OnServiceHistoryChanged;
        Messenger.UnregisterAll(this);
    }

    /// <inheritdoc />
    public void Receive(SettingsChangedMessage message)
    {
        _ = _dispatcherService.TryEnqueue(ApplySettingsSnapshot);
    }

    private void ApplySettingsSnapshot()
    {
        if (_settingsService is null)
        {
            return;
        }

        AppSettings settings = _settingsService.LoadSettingsSync();
        CurrencySymbol = string.IsNullOrWhiteSpace(settings.CurrencySymbol) ? "Rs." : settings.CurrencySymbol.Trim();
        IsPricingEnabled = settings.EnablePricing;
    }

    /// <summary>Asynchronously loads history records from storage and applies active filters.</summary>
    public async Task InitializeAsync()
    {
        IsActive = true;

        if (_isInitialized)
        {
            return;
        }

        _isInitialized = true;
        await LoadPageDataAsync();
        await RefreshDashboardAsync();
    }

    /// <inheritdoc />
    public void Receive(TransferBatchCompletedMessage message)
    {
        RefreshAfterChange();
    }

    private void OnServiceHistoryChanged(object? sender, EventArgs e)
    {
        RefreshAfterChange();
    }

    private void RefreshAfterChange()
    {
        if (!IsActive || !_isInitialized)
        {
            return;
        }

        _ = _dispatcherService.TryEnqueue(async () =>
        {
            await LoadPageDataAsync();
            await RefreshDashboardAsync();
        });
    }

    [RelayCommand]
    private void ToggleDensity() => IsCompactDensity = !IsCompactDensity;

    partial void OnSelectedPageSizeChanged(int value)
    {
        if (value > 0 && PageSize != value)
        {
            PageSize = value;
            CurrentPage = 1;
            _ = LoadPageDataAsync();
        }
    }

    partial void OnSelectedDashboardRangeChanged(string value) => _ = RefreshDashboardAsync();

    [RelayCommand]
    private void ToggleDashboard() => IsDashboardVisible = !IsDashboardVisible;

    private async Task RefreshDashboardAsync()
    {
        if (!_isInitialized)
        {
            return;
        }

        int days = SelectedDashboardRange switch
        {
            "Last 30 Days" => 30,
            "Last 90 Days" => 90,
            _ => 7
        };

        DateTime minDate = DateTime.Today.AddDays(-days);
        DateTime maxDate = DateTime.Today.AddDays(1);
        List<CopyHistoryRecord> records = await _copyHistoryService.GetRecordsByWeekAsync(minDate, maxDate);

        DashboardStats stats = _historyAnalysisService.BuildDashboard(records, days);
        Dashboard = stats;
        DailyTotals.UpdateFrom(stats.DailyTotals);
        WeeklyTotals.UpdateFrom(stats.WeeklyTotals);
        TopItems.UpdateFrom(stats.TopItems);
        FailureRateText = $"{Math.Round(stats.OverallFailureRate, 1)}%";

        int periodItems = stats.DailyTotals.Sum(d => d.TotalItems);
        long periodBytes = stats.DailyTotals.Sum(d => d.TotalBytes);
        int periodFailed = stats.DailyTotals.Sum(d => d.FailedItems);
        DailyChartSummaryText = $"{SelectedDashboardRange}: {periodItems} transfer(s), {FormattingHelpers.FormatBytes(periodBytes)}, {periodFailed} failed";
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilters();

    partial void OnSelectedDateFilterChanged(DateFilter value) => ApplyFilters();

    partial void OnSelectedStatusFilterChanged(StatusFilter value) => ApplyFilters();

    partial void OnSelectedDateFilterStringChanged(string value)
    {
        SelectedDateFilter = value switch
        {
            FilterToday => DateFilter.Today,
            FilterLast7Days => DateFilter.Last7Days,
            FilterThisMonth => DateFilter.ThisMonth,
            _ => DateFilter.Custom
        };
    }

    partial void OnSelectedStatusFilterStringChanged(string value)
    {
        if (!_isSyncingStatusChip)
        {
            _isSyncingStatusChip = true;
            IsFailedOnlyFilter = value == StatusFailed;
            _isSyncingStatusChip = false;
        }

        SelectedStatusFilter = value switch
        {
            StatusCompleted => StatusFilter.Completed,
            StatusFailed => StatusFilter.Failed,
            StatusSkipped => StatusFilter.Skipped,
            StatusCancelled => StatusFilter.Cancelled,
            _ => StatusFilter.All
        };
    }

    partial void OnIsFailedOnlyFilterChanged(bool value)
    {
        if (_isSyncingStatusChip)
        {
            return;
        }

        _isSyncingStatusChip = true;
        SelectedStatusFilterString = value ? StatusFailed : StatusAll;
        _isSyncingStatusChip = false;
    }

    [RelayCommand]
    private void SelectDatePreset(string preset)
    {
        if (!string.IsNullOrWhiteSpace(preset))
        {
            SelectedDateFilterString = preset;
        }
    }

    [RelayCommand]
    private async Task SortByColumnAsync(string columnKey)
    {
        HistorySortColumn target = columnKey switch
        {
            "Status" => HistorySortColumn.Status,
            "GameName" => HistorySortColumn.GameName,
            "BytesTransferred" => HistorySortColumn.BytesTransferred,
            "Amount" => HistorySortColumn.Amount,
            "DurationMs" => HistorySortColumn.DurationMs,
            _ => HistorySortColumn.Timestamp
        };

        if (SortColumn == target)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = target;
            SortDescending = target is HistorySortColumn.Timestamp
                or HistorySortColumn.BytesTransferred
                or HistorySortColumn.Amount
                or HistorySortColumn.DurationMs;
        }

        CurrentPage = 1;
        await LoadPageDataAsync();
    }

    [RelayCommand]
    private void CopySourcePath(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null || string.IsNullOrWhiteSpace(target.SourcePath))
        {
            return;
        }

        _clipboardService?.SetText(target.SourcePath);
        StatusMessage = $"Copied source path for {target.GameName}.";
    }

    [RelayCommand]
    private void CopyDestinationPath(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null || string.IsNullOrWhiteSpace(target.DestinationPath))
        {
            return;
        }

        _clipboardService?.SetText(target.DestinationPath);
        StatusMessage = $"Copied destination path for {target.GameName}.";
    }

    [RelayCommand]
    private void CopyPreferredPath(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null || string.IsNullOrWhiteSpace(target.PreferredPath))
        {
            return;
        }

        _clipboardService?.SetText(target.PreferredPath);
        StatusMessage = $"Copied path for {target.GameName}.";
    }

    /// <summary>
    /// Formats and copies a customer receipt for the selected history record or its batch.
    /// </summary>
    [RelayCommand]
    private void CopyBatchReceipt(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null)
        {
            return;
        }

        List<CopyHistoryRecord> batchRecords = Records
            .Where(r =>
                string.Equals(r.TargetDriveLetter, target.TargetDriveLetter, StringComparison.OrdinalIgnoreCase)
                && Math.Abs((r.Timestamp - target.Timestamp).TotalSeconds) <= 120)
            .ToList();

        if (batchRecords.Count == 0)
        {
            batchRecords.Add(target);
        }

        string destinationLabel = string.IsNullOrWhiteSpace(target.TargetDriveLabel)
            ? target.TargetDriveLetter
            : $"{target.TargetDriveLetter} ({target.TargetDriveLabel})";

        string receipt = CustomerReceiptFormatter.FormatReceipt(
            batchRecords.Select(r => (r.GameName, r.BytesTransferred, r.Amount)),
            destinationLabel,
            target.Timestamp);

        _clipboardService?.SetText(receipt);
        StatusMessage = $"Copied batch receipt for {batchRecords.Count} item(s).";
    }

    [RelayCommand]
    private void OpenSourceFolder(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null || string.IsNullOrWhiteSpace(target.SourcePath))
        {
            return;
        }

        _processService?.OpenInExplorer(target.SourcePath);
    }

    [RelayCommand]
    private void OpenDestinationFolder(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null || string.IsNullOrWhiteSpace(target.DestinationPath))
        {
            return;
        }

        _processService?.OpenInExplorer(target.DestinationPath);
    }

    [RelayCommand]
    private void OpenPreferredFolder(CopyHistoryRecord? record)
    {
        CopyHistoryRecord? target = record ?? SelectedRecord;
        if (target is null || string.IsNullOrWhiteSpace(target.PreferredPath))
        {
            return;
        }

        _processService?.OpenInExplorer(target.PreferredPath);
    }

    partial void OnSelectedRecordChanged(CopyHistoryRecord? value)
    {
        int selectionVersion = Interlocked.Increment(ref _drawerSelectionVersion);
        SelectedRecordSubFiles.Clear();

        if (value == null)
        {
            IsDrawerOpen = false;
            return;
        }

        IsDrawerOpen = true;

        if (!string.IsNullOrWhiteSpace(value.SubFilesJson) && value.SubFilesJson != "[]")
        {
            try
            {
                List<string>? files = JsonSerializer.Deserialize<List<string>>(value.SubFilesJson);
                if (files != null)
                {
                    SelectedRecordSubFiles.UpdateFrom(files);
                    return;
                }
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                _logger?.LogWarning(ex, "Failed to deserialize sub-files JSON for history record ID {RecordId}", value.Id);
            }
        }

        _ = LoadSelectedRecordSubFilesAsync(value.Id, selectionVersion);
    }

    private async Task LoadSelectedRecordSubFilesAsync(int recordId, int selectionVersion)
    {
        if (recordId <= 0)
        {
            return;
        }

        try
        {
            IReadOnlyList<string> files = await _copyHistoryService.GetRecordSubFilesAsync(recordId);
            if (Volatile.Read(ref _drawerSelectionVersion) != selectionVersion)
            {
                return;
            }

            if (_dispatcherService.HasThreadAccess)
            {
                SelectedRecordSubFiles.UpdateFrom(files);
            }
            else
            {
                _ = _dispatcherService.TryEnqueue(() =>
                {
                    if (Volatile.Read(ref _drawerSelectionVersion) == selectionVersion)
                    {
                        SelectedRecordSubFiles.UpdateFrom(files);
                    }
                });
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Failed to load sub-files for history record ID {RecordId}", recordId);
        }
    }

    [RelayCommand]
    private void CloseDrawer() => SelectedRecord = null;

    private void ApplyFilters()
    {
        if (!_isInitialized)
        {
            return;
        }

        CurrentPage = 1;
        _ = LoadPageDataAsync();
    }

    private (DateTime? StartDate, DateTime? EndDate, TransferStatus? Status, string? Search) BuildQueryFilters()
    {
        DateTime now = DateTime.Now;
        DateTime? startDate = SelectedDateFilter switch
        {
            DateFilter.Today => now.Date,
            DateFilter.Last7Days => now.AddDays(-7).Date,
            DateFilter.ThisMonth => new DateTime(now.Year, now.Month, 1),
            _ => null
        };

        DateTime? endDate = SelectedDateFilter switch
        {
            DateFilter.Today => now.Date.AddDays(1),
            DateFilter.Last7Days => now.Date.AddDays(1),
            DateFilter.ThisMonth => new DateTime(now.Year, now.Month, 1).AddMonths(1),
            _ => null
        };

        TransferStatus? statusFilter = SelectedStatusFilter switch
        {
            StatusFilter.Completed => TransferStatus.Completed,
            StatusFilter.Failed => TransferStatus.Failed,
            StatusFilter.Skipped => TransferStatus.Skipped,
            StatusFilter.Cancelled => TransferStatus.Cancelled,
            _ => null
        };

        string? search = string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim();
        return (startDate, endDate, statusFilter, search);
    }

    private async Task LoadPageDataAsync()
    {
        if (!_isInitialized)
        {
            return;
        }

        StatusMessage = "Loading page...";
        (DateTime? startDate, DateTime? endDate, TransferStatus? statusFilter, string? search) = BuildQueryFilters();

        Task<PagedResult<CopyHistoryRecord>> pageTask = _copyHistoryService.GetPagedRecordsAsync(
            startDate, endDate, statusFilter, search, CurrentPage, PageSize, SortColumn, SortDescending);
        Task<(int TotalItems, int SuccessfulItems, long TotalBytes, int TotalAmount)> statsTask = _copyHistoryService.GetFilteredStatsAsync(
            startDate, endDate, statusFilter, search);

        await Task.WhenAll(pageTask, statsTask);

        PagedResult<CopyHistoryRecord> pagedResult = await pageTask;
        (int totalItems, int successfulItems, long totalBytes, int totalAmount) = await statsTask;

        TotalRecordCount = pagedResult.TotalCount;
        TotalPages = Math.Max(1, pagedResult.TotalPages);
        HasNextPage = pagedResult.HasNextPage;
        HasPreviousPage = pagedResult.HasPreviousPage;

        PaginationSummaryText = $"Page {CurrentPage} of {TotalPages}";
        TotalRecordSummaryText = $"{TotalRecordCount:N0} transfer(s) found";

        List<CopyHistoryRecord> pageItems = [.. pagedResult.Items];
        _historyAnalysisService.ApplyBatchClustering(pageItems);
        Records.UpdateFrom(pageItems);

        string successRate = totalItems > 0 ? $"{Math.Round((double)successfulItems / totalItems * 100, 1)}%" : "0%";
        SelectedFilterStats = new HistoryStats(totalItems, successfulItems, totalBytes, totalAmount, successRate);
        LastUpdatedText = DateTime.Now.ToString("MMM d, HH:mm:ss", CultureInfo.InvariantCulture);

        HasNoRecords = TotalRecordCount == 0;
        HeaderSubtitle = $"{TotalRecordCount:N0} transfer(s) \u2022 {SelectedDateFilterString} \u2022 {SelectedStatusFilterString}";
        StatusMessage = $"Showing page {CurrentPage} of {TotalPages} ({Records.Count} records).";
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (HasNextPage)
        {
            CurrentPage++;
            await LoadPageDataAsync();
        }
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (HasPreviousPage)
        {
            CurrentPage--;
            await LoadPageDataAsync();
        }
    }

    [RelayCommand]
    private async Task FirstPageAsync()
    {
        if (CurrentPage > 1)
        {
            CurrentPage = 1;
            await LoadPageDataAsync();
        }
    }

    [RelayCommand]
    private async Task LastPageAsync()
    {
        if (CurrentPage < TotalPages)
        {
            CurrentPage = TotalPages;
            await LoadPageDataAsync();
        }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchQuery = string.Empty;
        SelectedStatusFilterString = StatusAll;
        SelectedDateFilterString = FilterAllTime;
    }

    [RelayCommand]
    private Task ExportToCsvAsync() => ExportHistoryCoreAsync(
        "CSV",
        ".csv",
        "CSV File",
        (filePath, records) => _reportService.ExportHistoryToCsvAsync(filePath, records));

    [RelayCommand]
    private Task ExportToXlsxAsync() => ExportHistoryCoreAsync(
        "XLSX",
        ".xlsx",
        "Excel Workbook",
        (filePath, records) => _reportService.ExportHistoryToXlsxAsync(filePath, records));

    [RelayCommand]
    private Task ExportToPdfAsync() => ExportHistoryCoreAsync(
        "PDF",
        ".pdf",
        "PDF Document",
        (filePath, records) => _reportService.ExportHistoryToPdfAsync(filePath, records, $"Easy-Copier Transfer History ({SelectedDateFilterString} / {SelectedStatusFilterString})"));

    private async Task ExportHistoryCoreAsync(
        string formatLabel,
        string extension,
        string fileTypeDescription,
        Func<string, List<CopyHistoryRecord>, Task<bool>> exportAction)
    {
        if (TotalRecordCount == 0)
        {
            StatusMessage = "No records to export.";
            return;
        }

        string fileName = $"EasyCopier_History_Export_{DateTime.Now:yyyy_MM_dd}{extension}";
        Dictionary<string, IList<string>> choices = new()
        {
            { fileTypeDescription, (string[])[extension] }
        };

        string? filePath = await _filePickerService.PickSaveFileAsync(fileName, choices);

        if (filePath != null)
        {
            StatusMessage = $"Exporting {formatLabel} records...";
            (DateTime? startDate, DateTime? endDate, TransferStatus? statusFilter, string? search) = BuildQueryFilters();
            List<CopyHistoryRecord> allFiltered = await _copyHistoryService.GetAllFilteredRecordsAsync(
                startDate, endDate, statusFilter, search, SortColumn, SortDescending);
            bool success = await exportAction(filePath, allFiltered);
            StatusMessage = success
                ? $"Exported {allFiltered.Count} record(s) to {Path.GetFileName(filePath)}"
                : "Export failed. Check logs.";
        }
    }
}
