using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;
using OpenPerf.UI.Converters;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

public enum ReportChartTab
{
    Fps,
    FrameTime,
    Utilization,
    Temperature,
    Clock,
    Power
}

/// <summary>GamePP-style match report page, shared identically between main sidebar navigation and --report standalone window.</summary>
public sealed partial class ReportsViewModel : ViewModelBase
{
    private readonly DaemonClientService _daemon;
    private readonly ReportLoaderService _reportLoader;
    private readonly SessionLoaderService _sessionLoader;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _copiedBannerCts;
    private readonly HashSet<string> _hiddenSeriesKeys = new(StringComparer.Ordinal);
    private int _listGeneration;
    private bool _suppressSelectionLoad;
    private int _currentOffset;

    public ReportsViewModel(
        LocalizationManager localization,
        DaemonClientService daemon,
        ReportLoaderService reportLoader,
        SessionLoaderService sessionLoader,
        bool isStandaloneMode = false)
        : base(localization)
    {
        _daemon = daemon;
        _reportLoader = reportLoader;
        _sessionLoader = sessionLoader;
        IsStandaloneMode = isStandaloneMode;

        if (!isStandaloneMode)
            _daemon.ReportReadyReceived += OnReportReadyReceived;
    }

    public event Action? ReportTimelineChanged;
    public event Action? SeriesVisibilityChanged;
    public event Action? ResetZoomRequested;
    public event Action<string>? WindowTitleChanged;
    public event Action<string>? CopySummaryToClipboardRequested;

    public bool IsStandaloneMode { get; }

    public ObservableCollection<ReportListEntry> Reports { get; } = new();
    public ObservableCollection<ReportFrameMetricChip> FrameMetricChips { get; } = new();
    public ObservableCollection<FpsBandItem> FpsDistributionSegments { get; } = new();
    public ObservableCollection<ReportInsightItem> Insights { get; } = new();
    public ObservableCollection<ReportHardwareGroupCard> HardwareGroups { get; } = new();
    public ObservableCollection<ReportSensorRow> HardwareSensorRows { get; } = new();
    public ObservableCollection<ReportChartSeriesToggle> ActiveSeriesToggles { get; } = new();

    [ObservableProperty] private ReportListEntry? _selectedReportEntry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReport))]
    [NotifyPropertyChangedFor(nameof(IsEmptyState))]
    private GamePerformanceReport? _currentReport;

    public bool HasReport => CurrentReport is not null;
    public bool IsEmptyState => CurrentReport is null && !IsLoading;

    [ObservableProperty] private LoadedSessionData? _loadedTimeline;
    [ObservableProperty] private bool _hasChartData;
    [ObservableProperty] private bool _isTimelineLoading;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsEmptyState))] private bool _isLoading;
    [ObservableProperty] private bool _hasMoreReports;
    [ObservableProperty] private string _errorMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFpsTab))]
    [NotifyPropertyChangedFor(nameof(IsFrameTimeTab))]
    [NotifyPropertyChangedFor(nameof(IsUtilizationTab))]
    [NotifyPropertyChangedFor(nameof(IsTemperatureTab))]
    [NotifyPropertyChangedFor(nameof(IsClockTab))]
    [NotifyPropertyChangedFor(nameof(IsPowerTab))]
    private ReportChartTab _selectedChartTab = ReportChartTab.Fps;

    public bool IsFpsTab => SelectedChartTab == ReportChartTab.Fps;
    public bool IsFrameTimeTab => SelectedChartTab == ReportChartTab.FrameTime;
    public bool IsUtilizationTab => SelectedChartTab == ReportChartTab.Utilization;
    public bool IsTemperatureTab => SelectedChartTab == ReportChartTab.Temperature;
    public bool IsClockTab => SelectedChartTab == ReportChartTab.Clock;
    public bool IsPowerTab => SelectedChartTab == ReportChartTab.Power;

    // Header, Platform & Smoothness Grade
    [ObservableProperty] private string _gameTitleText = string.Empty;
    [ObservableProperty] private string _sessionTimeText = string.Empty;
    [ObservableProperty] private string _platformSummaryText = string.Empty;
    [ObservableProperty] private string _durationText = string.Empty;
    [ObservableProperty] private bool _copiedRecently;

    [ObservableProperty] private bool _hasSmoothnessGrade;
    [ObservableProperty] private string _gradeCode = string.Empty;
    [ObservableProperty] private string _gradeLabel = string.Empty;
    [ObservableProperty] private string _gradeDescription = string.Empty;
    [ObservableProperty] private string _gradeAccentHex = "#10B981";
    [ObservableProperty] private string _gradeBgHex = "#1E10B981";

    // Hero KPI Strip & Frame Pacing Chips
    [ObservableProperty] private bool _hasAvgFps;
    [ObservableProperty] private string _avgFpsText = string.Empty;

    [ObservableProperty] private bool _hasOnePercentLow;
    [ObservableProperty] private string _onePercentLowText = string.Empty;
    [ObservableProperty] private bool _hasPointOnePercentLow;
    [ObservableProperty] private string _pointOnePercentLowText = string.Empty;

    [ObservableProperty] private bool _hasFpsRange;
    [ObservableProperty] private string _fpsRangeText = string.Empty;

    [ObservableProperty] private bool _hasFrameMetrics;
    [ObservableProperty] private bool _hasFpsDistribution;
    [ObservableProperty] private bool _hasInsights;
    [ObservableProperty] private string _hoverReadoutText = string.Empty;

    [ObservableProperty] private bool _hasEnergy;
    [ObservableProperty] private string _energyText = string.Empty;
    [ObservableProperty] private bool _hasCost;
    [ObservableProperty] private string _costText = string.Empty;

    [ObservableProperty] private bool _hasCo2;
    [ObservableProperty] private string _co2Text = string.Empty;

    [ObservableProperty] private bool _hasHardwareGroups;
    [ObservableProperty] private bool _hasHardwareTable;

    partial void OnSelectedReportEntryChanged(ReportListEntry? value)
    {
        if (_suppressSelectionLoad || value is null)
            return;
        _ = LoadReportByIdOrFileAsync(value.ReportId, value.ReportPath);
    }

    partial void OnSelectedChartTabChanged(ReportChartTab value)
    {
        UpdateHasChartDataForTab();
        ReportTimelineChanged?.Invoke();
    }

    [RelayCommand]
    private void SelectChartTab(ReportChartTab tab) => SelectedChartTab = tab;

    [RelayCommand]
    private void ResetZoom() => ResetZoomRequested?.Invoke();

    [RelayCommand]
    private void CopyReportSummary()
    {
        if (CurrentReport is null)
            return;

        string summary = ReportAnalyticsHelper.BuildCopySummaryText(Loc, CurrentReport);
        if (summary.Length == 0)
            return;

        CopySummaryToClipboardRequested?.Invoke(summary);
        _copiedBannerCts?.Cancel();
        _copiedBannerCts?.Dispose();
        _copiedBannerCts = new CancellationTokenSource();
        CopiedRecently = true;
        _ = HideCopiedAfterDelayAsync(_copiedBannerCts.Token);
    }

    private async Task HideCopiedAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(2000, ct);
            CopiedRecently = false;
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    public async Task RefreshReportsAsync()
    {
        int generation = ++_listGeneration;
        _currentOffset = 0;
        ErrorMessage = string.Empty;
        ReportListItem[] items = Array.Empty<ReportListItem>();

        IpcCommandResult ipc = await _daemon.ListReportsAsync(0);
        if (IsDisposed || generation != _listGeneration)
            return;
        if (ipc.Ok && ipc.Response?.Reports is { } remote)
            items = remote;
        else
        {
            try { items = await Task.Run(() => _reportLoader.DiscoverLocalReports(50).ToArray()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!IsDisposed && generation == _listGeneration)
                    ErrorMessage = Loc.Format("ui.report.load_error", error.Message);
                return;
            }
        }

        if (IsDisposed || generation != _listGeneration)
            return;

        _suppressSelectionLoad = true;
        try
        {
            Guid? previousId = SelectedReportEntry?.ReportId ?? CurrentReport?.ReportId;
            Reports.Clear();
            foreach (ReportListItem item in items)
                Reports.Add(BuildListEntry(item));

            HasMoreReports = items.Length >= 50;
            if (previousId is { } id && Reports.FirstOrDefault(r => r.ReportId == id) is { } match)
                SelectedReportEntry = match;
            else if (CurrentReport is null && _loadCts is null && Reports.Count > 0)
            {
                _suppressSelectionLoad = false;
                SelectedReportEntry = Reports[0];
            }
        }
        finally
        {
            _suppressSelectionLoad = false;
        }
    }

    [RelayCommand]
    private async Task LoadMoreReportsAsync()
    {
        int generation = _listGeneration;
        int nextOffset = _currentOffset + 50;
        IpcCommandResult ipc = await _daemon.ListReportsAsync(nextOffset);
        if (IsDisposed || generation != _listGeneration)
            return;
        if (!ipc.Ok || ipc.Response?.Reports is not { Length: > 0 } more)
        {
            HasMoreReports = false;
            return;
        }

        _currentOffset = nextOffset;
        foreach (ReportListItem item in more)
        {
            if (Reports.All(existing => existing.ReportId != item.ReportId))
                Reports.Add(BuildListEntry(item));
        }
        HasMoreReports = more.Length >= 50;
    }

    public async Task DeleteReportAsync(ReportListEntry entry)
    {
        bool deleted = false;
        IpcCommandResult ipc = await _daemon.DeleteReportAsync(entry.ReportId);
        if (ipc.Ok)
            deleted = true;
        else
        {
            try
            {
                var store = new ReportStore(ReportLoaderService.ReportsDirectory);
                deleted = store.Delete(entry.ReportId);
            }
            catch { }
        }

        if (IsDisposed || !deleted)
            return;

        bool wasSelected = SelectedReportEntry?.ReportId == entry.ReportId || CurrentReport?.ReportId == entry.ReportId;
        Reports.Remove(entry);
        if (wasSelected)
        {
            if (Reports.Count > 0)
                SelectedReportEntry = Reports[0];
            else
            {
                _loadCts?.Cancel();
                IsLoading = false;
                IsTimelineLoading = false;
                CurrentReport = null;
                LoadedTimeline = null;
                FrameMetricChips.Clear();
                FpsDistributionSegments.Clear();
                Insights.Clear();
                HardwareGroups.Clear();
                HardwareSensorRows.Clear();
                ClearSeriesToggles();
                HasFrameMetrics = false;
                HasFpsDistribution = false;
                HasInsights = false;
                HasHardwareGroups = false;
                HasHardwareTable = false;
                HasChartData = false;
                HoverReadoutText = string.Empty;
                ReportTimelineChanged?.Invoke();
            }
        }
    }

    public Task LoadReportByIdAsync(Guid reportId) => LoadReportByIdOrFileAsync(reportId, null);

    public Task LoadReportFileAsync(string path) => LoadReportByIdOrFileAsync(null, path);

    public void ShowInvalidUuidError(string rawValue)
    {
        CurrentReport = null;
        LoadedTimeline = null;
        ErrorMessage = Loc.Format("ui.report.invalid_id", rawValue);
    }

    private async Task LoadReportByIdOrFileAsync(Guid? reportId, string? knownPath)
    {
        if (IsDisposed)
            return;
        _loadCts?.Cancel();
        using var load = new CancellationTokenSource();
        _loadCts = load;
        CancellationToken ct = load.Token;

        IsLoading = reportId is null || CurrentReport is null;
        ErrorMessage = string.Empty;
        try
        {
            GamePerformanceReport? report = null;
            if (knownPath is not null && (reportId is null || File.Exists(knownPath)))
                report = await _reportLoader.ReadReportFileAsync(knownPath, ct);

            if (report is null && reportId is { } id)
            {
                report = await _reportLoader.TryReadLocalReportByIdAsync(id, ct);
                ct.ThrowIfCancellationRequested();
                if (report is null)
                {
                    IpcCommandResult ipc = await _daemon.GetReportAsync(id, ct);
                    report = ipc.Response?.Report;
                }
            }

            ct.ThrowIfCancellationRequested();
            if (report is null)
            {
                ErrorMessage = Loc.Format("ui.report.load_error", reportId?.ToString("D") ?? knownPath ?? string.Empty);
                return;
            }

            IsLoading = false;
            await ApplyLoadedReportAsync(report, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (!ct.IsCancellationRequested)
                ErrorMessage = Loc.Format("ui.report.load_error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, load))
            {
                _loadCts = null;
                if (!ct.IsCancellationRequested)
                {
                    IsLoading = false;
                    IsTimelineLoading = false;
                }
            }
        }
    }

    private async Task ApplyLoadedReportAsync(GamePerformanceReport report, CancellationToken ct)
    {
        CurrentReport = report;
        LoadedTimeline = null;
        UpdateHasChartDataForTab();
        SyncSelectionToReport(report);
        PopulateSummary(report);
        IsTimelineLoading = true;
        ReportTimelineChanged?.Invoke();
        WindowTitleChanged?.Invoke(Loc.Format("ui.report.window_title_pattern", GameTitleText));

        LoadedSessionData? timeline = null;
        try
        {
            timeline = await _sessionLoader.TryLoadFromRawFilesAsync(report.RawFiles, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }

        ct.ThrowIfCancellationRequested();
        IsTimelineLoading = false;
        LoadedTimeline = timeline;
        UpdateHasChartDataForTab();
        ReportTimelineChanged?.Invoke();
    }

    private void SyncSelectionToReport(GamePerformanceReport report)
    {
        if (SelectedReportEntry?.ReportId == report.ReportId)
            return;

        ReportListEntry? match = Reports.FirstOrDefault(r => r.ReportId == report.ReportId);
        if (match is null)
            return;

        _suppressSelectionLoad = true;
        try { SelectedReportEntry = match; }
        finally { _suppressSelectionLoad = false; }
    }

    private void PopulateSummary(GamePerformanceReport report)
    {
        GameTitleText = !string.IsNullOrWhiteSpace(report.GameDisplayName) ? report.GameDisplayName : "OpenPerf";
        SessionTimeText = $"{report.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {report.EndedUtc.ToLocalTime():HH:mm}";
        PlatformSummaryText = ReportAnalyticsHelper.BuildPlatformSummaryText(report.Hardware);
        DurationText = MetricFormatter.FormatDuration(report.DurationSeconds, "");
        HoverReadoutText = string.Empty;

        SmoothnessAssessment? grade = ReportAnalyticsHelper.EvaluateSmoothness(Loc, report.Frames);
        HasSmoothnessGrade = grade is not null;
        if (grade is not null)
        {
            GradeCode = grade.GradeCode;
            GradeLabel = grade.Label;
            GradeDescription = grade.Description;
            GradeAccentHex = grade.AccentHex;
            GradeBgHex = grade.BgHex;
        }
        else
        {
            GradeCode = string.Empty;
            GradeLabel = string.Empty;
            GradeDescription = string.Empty;
        }

        HasAvgFps = double.IsFinite(report.Frames.AverageFps);
        AvgFpsText = HasAvgFps ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.AverageFps:F0}") : string.Empty;

        HasOnePercentLow = double.IsFinite(report.Frames.OnePercentLowFps);
        OnePercentLowText = HasOnePercentLow ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.OnePercentLowFps:F0}") : string.Empty;

        HasPointOnePercentLow = double.IsFinite(report.Frames.PointOnePercentLowFps);
        PointOnePercentLowText = HasPointOnePercentLow
            ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.PointOnePercentLowFps:F0}")
            : string.Empty;

        HasFpsRange = double.IsFinite(report.Frames.MinFps) && double.IsFinite(report.Frames.MaxFps);
        FpsRangeText = HasFpsRange
            ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.MinFps:F0} / {report.Frames.MaxFps:F0}")
            : string.Empty;

        FrameMetricChips.Clear();
        if (report.Frames.FrameCount > 0)
        {
            FrameMetricChips.Add(new()
            {
                Label = Loc.T("ui.report.total_frames"),
                Value = report.Frames.FrameCount.ToString("N0", CultureInfo.InvariantCulture)
            });
        }
        if (double.IsFinite(report.Frames.MedianFrameTimeMs))
        {
            FrameMetricChips.Add(new()
            {
                Label = Loc.T("ui.report.median_ft"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{report.Frames.MedianFrameTimeMs:F1} ms")
            });
        }
        if (double.IsFinite(report.Frames.P95FrameTimeMs))
        {
            FrameMetricChips.Add(new()
            {
                Label = Loc.T("ui.report.p95_ft"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{report.Frames.P95FrameTimeMs:F1} ms")
            });
        }
        if (double.IsFinite(report.Frames.P99FrameTimeMs))
        {
            FrameMetricChips.Add(new()
            {
                Label = Loc.T("ui.report.p99_ft"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{report.Frames.P99FrameTimeMs:F1} ms")
            });
        }
        if (report.Frames.FrameCount > 0 && report.Frames.StutterFrames >= 0)
        {
            double stutterPct = report.Frames.StutterFrames * 100.0 / report.Frames.FrameCount;
            FrameMetricChips.Add(new()
            {
                Label = Loc.T("ui.report.stutter_frames"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{report.Frames.StutterFrames:N0} ({stutterPct:F1}%)")
            });
        }
        HasFrameMetrics = FrameMetricChips.Count > 0;

        FpsDistributionSegments.Clear();
        foreach (FpsBandItem band in ReportAnalyticsHelper.BuildFpsDistribution(report.Frames.FpsTimeDistribution, 620.0))
            FpsDistributionSegments.Add(band);
        HasFpsDistribution = FpsDistributionSegments.Count > 0;

        Insights.Clear();
        foreach (ReportInsightItem insight in ReportAnalyticsHelper.BuildInsights(Loc, report))
            Insights.Add(insight);
        HasInsights = Insights.Count > 0;

        SystemConsumption c = report.Energy.Consumption;
        HasEnergy = double.IsFinite(c.ConsumedEnergyKwh);
        EnergyText = HasEnergy ? MetricFormatter.FormatKwh(c.ConsumedEnergyKwh, "") : string.Empty;
        HasCost = double.IsFinite(c.EstimatedElectricityCost);
        CostText = HasCost ? string.Create(CultureInfo.InvariantCulture, $"{c.EstimatedElectricityCost:F3}") : string.Empty;

        HasCo2 = double.IsFinite(c.EstimatedCo2Grams) || double.IsFinite(c.EstimatedCo2Kg);
        Co2Text = HasCo2 ? MetricFormatter.FormatCo2(c.EstimatedCo2Grams, c.EstimatedCo2Kg, "") : string.Empty;

        HardwareGroups.Clear();
        foreach (ReportHardwareGroupCard group in ReportAnalyticsHelper.BuildHardwareGroups(Loc, report))
            HardwareGroups.Add(group);
        HasHardwareGroups = HardwareGroups.Count > 0;

        HardwareSensorRows.Clear();
        foreach ((string sensorId, MetricStatistics stat) in report.Sensors.OrderBy(static k => k.Key, StringComparer.Ordinal))
        {
            if (stat.SampleCount <= 0 || !double.IsFinite(stat.Avg))
                continue;
            if (SensorMetadataHelper.IsMetadataOnlySeries(sensorId))
                continue;

            HardwareSensorRows.Add(ReportAnalyticsHelper.CreateFormattedRow(Loc, sensorId, stat));
        }
        HasHardwareTable = HardwareSensorRows.Count > 0;
    }

    public bool IsSeriesVisible(string seriesKey) => !_hiddenSeriesKeys.Contains(seriesKey);

    private void UpdateHasChartDataForTab()
    {
        LoadedSessionData? data = LoadedTimeline;
        if (data is null)
        {
            ClearSeriesToggles();
            HasChartData = false;
            return;
        }

        var items = BuildSeriesTogglesForTab(data, SelectedChartTab);
        ReplaceSeriesToggles(items);
        HasChartData = items.Count > 0;
    }

    private List<ReportChartSeriesToggle> BuildSeriesTogglesForTab(LoadedSessionData data, ReportChartTab tab)
    {
        var items = new List<ReportChartSeriesToggle>(4);
        switch (tab)
        {
            case ReportChartTab.Fps when data.HasFrameData:
                AddSeriesToggle(items, "fps", Loc.T("ui.report.series_fps"), "#22D3EE");
                break;

            case ReportChartTab.FrameTime when data.HasFrameData:
                AddSeriesToggle(items, "frametime", Loc.T("ui.report.series_frametime"), "#3B82F6");
                break;

            case ReportChartTab.Utilization:
                TryAddExtendedSeriesToggle(items, data, "cpu.load_percent");
                TryAddExtendedSeriesToggle(items, data, "gpu.0.load_percent");
                TryAddExtendedSeriesToggle(items, data, "memory.physical_used_percent");
                break;

            case ReportChartTab.Temperature:
                TryAddExtendedSeriesToggle(items, data, "cpu.temperature_c");
                TryAddExtendedSeriesToggle(items, data, "gpu.0.temperature_c");
                TryAddExtendedSeriesToggle(items, data, "gpu.0.hotspot_c");
                TryAddExtendedSeriesToggle(items, data, "disk.nvme_temperature_c");
                break;

            case ReportChartTab.Clock:
                TryAddExtendedSeriesToggle(items, data, "cpu.effective_mhz");
                TryAddExtendedSeriesToggle(items, data, "gpu.0.core_mhz");
                break;

            case ReportChartTab.Power:
                if (data.SystemPowerSeries.Any())
                    AddSeriesToggle(items, "system.power", Loc.T("ui.report.series_system_power"), "#FB7185");
                if (data.HasGpuWatts || data.FindPlottableSeries("gpu.0.tbp_watts") is not null)
                    AddSeriesToggle(items, "gpu.0.power", Loc.T("ui.report.series_gpu_power"), "#F59E0B");
                if (data.HasCpuWatts || data.FindPlottableSeries("cpu.package_watts") is not null)
                    AddSeriesToggle(items, "cpu.package_watts", Loc.T("ui.report.series_cpu_power"), "#A78BFA");
                break;
        }
        return items;
    }

    private void TryAddExtendedSeriesToggle(List<ReportChartSeriesToggle> target, LoadedSessionData data, string sensorId)
    {
        ExtendedSensorSeries? series = data.FindPlottableSeries(sensorId);
        if (series is null)
            return;

        AddSeriesToggle(target, sensorId, SensorMetadataHelper.GetDisplayName(Loc, sensorId), series.ColorHex);
    }

    private void AddSeriesToggle(List<ReportChartSeriesToggle> target, string key, string label, string colorHex)
        => target.Add(new ReportChartSeriesToggle(key, label, colorHex, !_hiddenSeriesKeys.Contains(key)));

    private void ReplaceSeriesToggles(List<ReportChartSeriesToggle> next)
    {
        ClearSeriesToggles();
        foreach (ReportChartSeriesToggle item in next)
        {
            item.PropertyChanged += OnSeriesTogglePropertyChanged;
            ActiveSeriesToggles.Add(item);
        }
    }

    private void ClearSeriesToggles()
    {
        foreach (ReportChartSeriesToggle existing in ActiveSeriesToggles)
            existing.PropertyChanged -= OnSeriesTogglePropertyChanged;
        ActiveSeriesToggles.Clear();
    }

    private void OnSeriesTogglePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ReportChartSeriesToggle item || e.PropertyName != nameof(ReportChartSeriesToggle.IsVisible))
            return;

        if (item.IsVisible)
            _hiddenSeriesKeys.Remove(item.SeriesKey);
        else
            _hiddenSeriesKeys.Add(item.SeriesKey);

        SeriesVisibilityChanged?.Invoke();
    }

    private ReportListEntry BuildListEntry(ReportListItem item)
    {
        string date = item.EndedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string duration = double.IsFinite(item.DurationSeconds) && item.DurationSeconds >= 0
            ? MetricFormatter.FormatDuration(item.DurationSeconds, string.Empty)
            : string.Empty;
        string fps = double.IsFinite(item.AverageFps) && item.AverageFps > 0
            ? string.Format(CultureInfo.InvariantCulture, Loc.T("ui.report.avg_fps_short"), Math.Round(item.AverageFps).ToString("0", CultureInfo.InvariantCulture))
            : string.Empty;
        return new ReportListEntry(item, date, duration, fps);
    }

    private async void OnReportReadyReceived(ReportNotice notice)
    {
        await RefreshReportsAsync();
        if (CurrentReport is null && _loadCts is null)
            await LoadReportByIdAsync(notice.ReportId);
    }

    protected override void OnLocaleChanged()
    {
        foreach (ReportListEntry entry in Reports)
        {
            entry.FormattedDate = entry.EndedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            entry.AverageFpsText = double.IsFinite(entry.Item.AverageFps) && entry.Item.AverageFps > 0
                ? string.Format(CultureInfo.InvariantCulture, Loc.T("ui.report.avg_fps_short"), Math.Round(entry.Item.AverageFps).ToString("0", CultureInfo.InvariantCulture))
                : string.Empty;
        }

        if (CurrentReport is not null)
        {
            PopulateSummary(CurrentReport);
            UpdateHasChartDataForTab();
            WindowTitleChanged?.Invoke(Loc.Format("ui.report.window_title_pattern", GameTitleText));
            ReportTimelineChanged?.Invoke();
        }
    }

    protected override void DisposeManaged()
    {
        if (!IsStandaloneMode)
            _daemon.ReportReadyReceived -= OnReportReadyReceived;
        ClearSeriesToggles();
        _copiedBannerCts?.Cancel();
        _copiedBannerCts?.Dispose();
        _loadCts?.Cancel();
    }
}
