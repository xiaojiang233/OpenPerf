using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;
using OpenPerf.UI.Converters;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

/// <summary>Compact GamePP-style post-game performance summary popup ViewModel.</summary>
public sealed partial class PostGamePopupViewModel : ViewModelBase
{
    private const double DistributionBarTotalWidth = 400.0;

    private readonly DaemonClientService _daemon;
    private readonly ReportLoaderService _reportLoader;
    private readonly SessionLoaderService _sessionLoader;
    private readonly Action<Guid> _onViewFullReport;
    private readonly Action _onCloseRequested;
    private CancellationTokenSource? _loadCts;
    private GamePerformanceReport? _currentReport;

    public PostGamePopupViewModel(
        LocalizationManager localization,
        DaemonClientService daemon,
        ReportLoaderService reportLoader,
        SessionLoaderService sessionLoader,
        Action<Guid> onViewFullReport,
        Action onCloseRequested)
        : base(localization)
    {
        _daemon = daemon;
        _reportLoader = reportLoader;
        _sessionLoader = sessionLoader;
        _onViewFullReport = onViewFullReport;
        _onCloseRequested = onCloseRequested;
    }

    public event Action? TimelineChanged;

    public Guid ReportId { get; private set; }
    public LoadedSessionData? Timeline { get; private set; }

    public ObservableCollection<FpsBandItem> FpsDistributionSegments { get; } = new();
    public ObservableCollection<TelemetryMetricLine> CpuMetrics { get; } = new();
    public ObservableCollection<TelemetryMetricLine> GpuMetrics { get; } = new();
    public ObservableCollection<TelemetryMetricLine> MemoryDiskMetrics { get; } = new();
    public ObservableCollection<TelemetryMetricLine> EnergyMetrics { get; } = new();

    [ObservableProperty] private string _gameTitle = "OpenPerf";
    [ObservableProperty] private string _sessionTimeText = string.Empty;
    [ObservableProperty] private string _durationText = string.Empty;
    [ObservableProperty] private bool _hasDuration;

    [ObservableProperty] private bool _hasSmoothnessGrade;
    [ObservableProperty] private string _gradeCode = string.Empty;
    [ObservableProperty] private string _gradeLabel = string.Empty;
    [ObservableProperty] private string _gradeAccentHex = "#10B981";
    [ObservableProperty] private string _gradeBgHex = "#1E10B981";

    [ObservableProperty] private bool _hasAvgFps;
    [ObservableProperty] private string _avgFpsText = string.Empty;
    [ObservableProperty] private bool _hasFpsRange;
    [ObservableProperty] private string _fpsRangeText = string.Empty;

    [ObservableProperty] private bool _hasOnePercentLow;
    [ObservableProperty] private string _onePercentLowText = string.Empty;

    [ObservableProperty] private bool _hasThirdHero;
    [ObservableProperty] private string _thirdHeroLabel = string.Empty;
    [ObservableProperty] private string _thirdHeroValue = string.Empty;
    [ObservableProperty] private bool _hasStutterSummary;
    [ObservableProperty] private string _stutterSummaryText = string.Empty;

    [ObservableProperty] private bool _hasFpsDistribution;
    [ObservableProperty] private bool _hasChartData;
    [ObservableProperty] private bool _hasCpuCard;
    [ObservableProperty] private bool _hasGpuCard;
    [ObservableProperty] private bool _hasMemoryDiskCard;
    [ObservableProperty] private bool _hasEnergyCard;
    [ObservableProperty] private string _errorMessage = string.Empty;

    public async Task LoadReportAsync(Guid reportId, string? knownPath = null)
    {
        if (IsDisposed)
            return;
        _loadCts?.Cancel();
        using var load = new CancellationTokenSource();
        _loadCts = load;
        CancellationToken ct = load.Token;

        ReportId = reportId;
        ErrorMessage = string.Empty;

        try
        {
            GamePerformanceReport? report = null;
            if (!string.IsNullOrWhiteSpace(knownPath) && File.Exists(knownPath))
                report = await _reportLoader.ReadReportFileAsync(knownPath, ct);

            report ??= await _reportLoader.TryReadLocalReportByIdAsync(reportId, ct);
            ct.ThrowIfCancellationRequested();
            if (report is null)
            {
                IpcCommandResult ipc = await _daemon.GetReportAsync(reportId, ct);
                if (ipc.Ok && ipc.Response?.Report is { } remote)
                    report = remote;
            }

            ct.ThrowIfCancellationRequested();
            if (report is null)
            {
                ErrorMessage = Loc.Format("ui.report.load_error", reportId.ToString("D"));
                return;
            }

            _currentReport = report;
            ApplyReportSummary(report);

            LoadedSessionData? timeline = null;
            try
            {
                timeline = await _sessionLoader.TryLoadFromRawFilesAsync(report.RawFiles, ct, maxChartBuckets: 240);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }

            ct.ThrowIfCancellationRequested();
            Timeline = timeline;
            HasChartData = timeline?.HasFrameData == true;
            TimelineChanged?.Invoke();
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
                _loadCts = null;
        }
    }

    public void ShowInvalidIdError(string raw) =>
        ErrorMessage = Loc.Format("ui.report.invalid_id", raw);

    [RelayCommand]
    private void ViewFullReport()
    {
        if (ReportId != Guid.Empty)
            _onViewFullReport(ReportId);
    }

    [RelayCommand]
    private void ClosePopup() => _onCloseRequested();

    private void ApplyReportSummary(GamePerformanceReport report)
    {
        GameTitle = !string.IsNullOrWhiteSpace(report.GameDisplayName) ? report.GameDisplayName : "OpenPerf";
        SessionTimeText = $"{report.StartedUtc.ToLocalTime():HH:mm} — {report.EndedUtc.ToLocalTime():HH:mm}";
        DurationText = MetricFormatter.FormatDuration(report.DurationSeconds, string.Empty);
        HasDuration = DurationText.Length > 0;

        SmoothnessAssessment? grade = ReportAnalyticsHelper.EvaluateSmoothness(Loc, report.Frames);
        HasSmoothnessGrade = grade is not null;
        if (grade is not null)
        {
            GradeCode = grade.GradeCode;
            GradeLabel = grade.Label;
            GradeAccentHex = grade.AccentHex;
            GradeBgHex = grade.BgHex;
        }
        else
        {
            GradeCode = string.Empty;
            GradeLabel = string.Empty;
        }

        HasAvgFps = double.IsFinite(report.Frames.AverageFps) && report.Frames.AverageFps > 0;
        AvgFpsText = HasAvgFps ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.AverageFps:F0}") : string.Empty;

        HasFpsRange = double.IsFinite(report.Frames.MinFps) && double.IsFinite(report.Frames.MaxFps);
        FpsRangeText = HasFpsRange
            ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.MinFps:F0} ~ {report.Frames.MaxFps:F0} FPS")
            : string.Empty;

        HasOnePercentLow = double.IsFinite(report.Frames.OnePercentLowFps) && report.Frames.OnePercentLowFps > 0;
        OnePercentLowText = HasOnePercentLow ? string.Create(CultureInfo.InvariantCulture, $"{report.Frames.OnePercentLowFps:F0}") : string.Empty;

        if (double.IsFinite(report.Frames.P99FrameTimeMs) && report.Frames.P99FrameTimeMs > 0)
        {
            HasThirdHero = true;
            ThirdHeroLabel = Loc.T("ui.popup.p99_ms");
            ThirdHeroValue = string.Create(CultureInfo.InvariantCulture, $"{report.Frames.P99FrameTimeMs:F1} ms");
        }
        else if (double.IsFinite(report.Frames.MaxFps) && report.Frames.MaxFps > 0)
        {
            HasThirdHero = true;
            ThirdHeroLabel = Loc.T("ui.popup.max_fps");
            ThirdHeroValue = string.Create(CultureInfo.InvariantCulture, $"{report.Frames.MaxFps:F0}");
        }
        else
        {
            HasThirdHero = false;
            ThirdHeroLabel = string.Empty;
            ThirdHeroValue = string.Empty;
        }

        if (report.Frames.FrameCount > 0 && report.Frames.StutterFrames >= 0)
        {
            double pct = report.Frames.StutterFrames * 100.0 / report.Frames.FrameCount;
            HasStutterSummary = true;
            StutterSummaryText = string.Create(CultureInfo.InvariantCulture, $"{Loc.T("ui.report.stutter_frames")}: {pct:F1}%");
        }
        else
        {
            HasStutterSummary = false;
            StutterSummaryText = string.Empty;
        }

        PopulateFpsDistribution(report.Frames.FpsTimeDistribution);
        PopulateHardwareCards(report);
    }

    private void PopulateFpsDistribution(FpsBand[]? bands)
    {
        FpsDistributionSegments.Clear();
        foreach (FpsBandItem item in ReportAnalyticsHelper.BuildFpsDistribution(bands, DistributionBarTotalWidth, minVisiblePercent: 0.5))
            FpsDistributionSegments.Add(item);

        HasFpsDistribution = FpsDistributionSegments.Count > 0;
    }

    private void PopulateHardwareCards(GamePerformanceReport report)
    {
        Dictionary<string, MetricStatistics> sensors = report.Sensors;

        CpuMetrics.Clear();
        AddAvgMaxRow(CpuMetrics, sensors, "cpu.temperature_c", "ui.popup.temp_avg_max", "°C", "F1");
        AddAvgRow(CpuMetrics, sensors, "cpu.load_percent", "ui.popup.load_avg", "%", "F0");
        AddAvgRow(CpuMetrics, sensors, "cpu.package_watts", "ui.popup.power_avg", "W", "F1");
        AddAvgRow(CpuMetrics, sensors, "cpu.effective_mhz", "ui.popup.clock_avg", "MHz", "F0");
        HasCpuCard = CpuMetrics.Count > 0;

        GpuMetrics.Clear();
        AddAvgMaxRow(GpuMetrics, sensors, "gpu.0.temperature_c", "ui.popup.temp_avg_max", "°C", "F1");
        AddAvgRow(GpuMetrics, sensors, "gpu.0.load_percent", "ui.popup.load_avg", "%", "F0");
        if (!AddAvgRow(GpuMetrics, sensors, "gpu.0.tbp_watts", "ui.popup.power_avg", "W", "F1"))
            AddAvgRow(GpuMetrics, sensors, "gpu.0.watts", "ui.popup.power_avg", "W", "F1");
        if (TryGetValidSensor(sensors, "gpu.0.memory_used_mb", out MetricStatistics vram) && double.IsFinite(vram.Max))
        {
            string val = vram.Max >= 1024
                ? string.Create(CultureInfo.InvariantCulture, $"{vram.Max / 1024.0:F1} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{vram.Max:F0} MB");
            GpuMetrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.popup.vram_peak"), Value = val });
        }
        HasGpuCard = GpuMetrics.Count > 0;

        MemoryDiskMetrics.Clear();
        if (TryGetValidSensor(sensors, "memory.physical_used_gb", out MetricStatistics ramGb))
        {
            string val = double.IsFinite(ramGb.Max)
                ? string.Create(CultureInfo.InvariantCulture, $"{ramGb.Avg:F1} / {ramGb.Max:F1} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{ramGb.Avg:F1} GB");
            MemoryDiskMetrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.popup.ram_avg_peak"), Value = val });
        }
        else
        {
            AddAvgRow(MemoryDiskMetrics, sensors, "memory.physical_used_percent", "ui.hardware.usage", "%", "F0");
        }
        if (TryGetValidSensor(sensors, "memory.game_working_set_mb", out MetricStatistics gameRam) && double.IsFinite(gameRam.Max))
        {
            string val = gameRam.Max >= 1024
                ? string.Create(CultureInfo.InvariantCulture, $"{gameRam.Max / 1024.0:F1} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{gameRam.Max:F0} MB");
            MemoryDiskMetrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.game_ram"), Value = val });
        }
        AddAvgMaxRow(MemoryDiskMetrics, sensors, "disk.nvme_temperature_c", "ui.hardware.nvme_temp", "°C", "F1");
        HasMemoryDiskCard = MemoryDiskMetrics.Count > 0;

        EnergyMetrics.Clear();
        if (double.IsFinite(report.Energy.AverageSystemWatts) && report.Energy.AverageSystemWatts > 0)
        {
            EnergyMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.popup.system_power_avg"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{report.Energy.AverageSystemWatts:F0} W")
            });
        }
        SystemConsumption c = report.Energy.Consumption;
        if (double.IsFinite(c.ConsumedEnergyKwh))
        {
            EnergyMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.report.energy_kwh"),
                Value = MetricFormatter.FormatKwh(c.ConsumedEnergyKwh, "")
            });
        }
        if (double.IsFinite(c.EstimatedElectricityCost))
        {
            EnergyMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.report.electricity_cost"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{c.EstimatedElectricityCost:F3}")
            });
        }
        if (double.IsFinite(c.EstimatedCo2Grams) || double.IsFinite(c.EstimatedCo2Kg))
        {
            EnergyMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.report.co2_grams"),
                Value = MetricFormatter.FormatCo2(c.EstimatedCo2Grams, c.EstimatedCo2Kg, "")
            });
        }
        HasEnergyCard = EnergyMetrics.Count > 0;
    }

    private bool AddAvgRow(
        ObservableCollection<TelemetryMetricLine> target,
        Dictionary<string, MetricStatistics> sensors,
        string sensorId,
        string labelKey,
        string unit,
        string format)
    {
        if (!TryGetValidSensor(sensors, sensorId, out MetricStatistics stat))
            return false;

        target.Add(new TelemetryMetricLine
        {
            Label = Loc.T(labelKey),
            Value = MetricFormatter.FormatDouble(stat.Avg, format, " " + unit, string.Empty)
        });
        return true;
    }

    private bool AddAvgMaxRow(
        ObservableCollection<TelemetryMetricLine> target,
        Dictionary<string, MetricStatistics> sensors,
        string sensorId,
        string labelKey,
        string unit,
        string format)
    {
        if (!TryGetValidSensor(sensors, sensorId, out MetricStatistics stat))
            return false;

        string text = double.IsFinite(stat.Max)
            ? string.Create(CultureInfo.InvariantCulture, $"{stat.Avg.ToString(format, CultureInfo.InvariantCulture)} / {stat.Max.ToString(format, CultureInfo.InvariantCulture)} {unit}")
            : MetricFormatter.FormatDouble(stat.Avg, format, " " + unit, string.Empty);

        target.Add(new TelemetryMetricLine { Label = Loc.T(labelKey), Value = text });
        return true;
    }

    private static bool TryGetValidSensor(
        Dictionary<string, MetricStatistics> sensors,
        string id,
        out MetricStatistics stat)
    {
        if (sensors.TryGetValue(id, out stat) && stat.SampleCount > 0 && double.IsFinite(stat.Avg))
            return true;

        stat = default;
        return false;
    }

    protected override void OnLocaleChanged()
    {
        if (_currentReport is not null)
            ApplyReportSummary(_currentReport);
    }

    protected override void DisposeManaged()
    {
        _loadCts?.Cancel();
    }
}
