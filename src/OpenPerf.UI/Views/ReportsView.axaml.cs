using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;
using OpenPerf.UI.ViewModels;
using ScottPlot;
using ScottPlot.Plottables;

namespace OpenPerf.UI.Views;

public sealed partial class ReportsView : UserControl
{
    private ReportsViewModel? _subscribedVm;
    private Crosshair? _crosshair;
    private AxisLimits _defaultLimits = new(0, 10, 0, 100);
    private double _lastHoverX = double.NaN;
    private readonly List<(string Key, Scatter Scatter, string Label, string Unit, string Format, double[] Xs, double[] Ys)> _plottedCurves = new(4);

    public ReportsView()
    {
        InitializeComponent();
        PlotThemeHelper.ConfigureChrome(ReportPlot);
        ReportPlot.PointerMoved += OnPlotPointerMoved;
        ReportPlot.PointerExited += OnPlotPointerExited;
        DataContextChanged += OnViewDataContextChanged;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        AttachSubscription(DataContext as ReportsViewModel);
        RenderChart();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachSubscription();
        ClearChart();
    }

    private void OnViewDataContextChanged(object? sender, EventArgs e)
    {
        if (!this.IsAttachedToVisualTree())
            return;
        AttachSubscription(DataContext as ReportsViewModel);
        RenderChart();
    }

    private void AttachSubscription(ReportsViewModel? vm)
    {
        if (ReferenceEquals(_subscribedVm, vm))
            return;

        DetachSubscription();
        _subscribedVm = vm;
        if (_subscribedVm is not null)
        {
            _subscribedVm.ReportTimelineChanged += RenderChart;
            _subscribedVm.SeriesVisibilityChanged += OnSeriesVisibilityChanged;
            _subscribedVm.ResetZoomRequested += ResetZoom;
            _subscribedVm.CopySummaryToClipboardRequested += OnCopySummaryRequested;
        }
    }

    private void DetachSubscription()
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.ReportTimelineChanged -= RenderChart;
            _subscribedVm.SeriesVisibilityChanged -= OnSeriesVisibilityChanged;
            _subscribedVm.ResetZoomRequested -= ResetZoom;
            _subscribedVm.CopySummaryToClipboardRequested -= OnCopySummaryRequested;
            _subscribedVm = null;
        }
    }

    private void ClearChart()
    {
        lock (ReportPlot.Plot.Sync)
            ReportPlot.Plot.Clear();
        _plottedCurves.Clear();
        _crosshair = null;
    }

    private async void OnCopySummaryRequested(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(text);
        }
        catch { }
    }

    private void RenderChart()
    {
        Plot plot = ReportPlot.Plot;
        lock (plot.Sync)
            RebuildChart(plot);
    }

    private void RebuildChart(Plot plot)
    {
        ClearChart();
        if (_subscribedVm is null)
        {
            ReportPlot.Refresh();
            return;
        }

        _lastHoverX = double.NaN;
        _subscribedVm.HoverReadoutText = string.Empty;

        PlotThemeHelper.ApplyDarkTheme(plot);
        plot.Axes.Right.IsVisible = false;
        plot.Legend.IsVisible = false;

        if (_subscribedVm.LoadedTimeline is not { } data)
        {
            ReportPlot.Refresh();
            return;
        }

        LocalizationManager loc = _subscribedVm.Loc;
        plot.Axes.Bottom.Label.Text = loc.T("ui.report.axis_time_s");

        switch (_subscribedVm.SelectedChartTab)
        {
            case ReportChartTab.Fps when data.HasFrameData:
                plot.Axes.Left.Label.Text = loc.T("ui.report.axis_fps");
                AddCurve(plot, "fps", data.FrameTimesSeconds, data.InstantFps,
                    PlotThemeHelper.InstantFpsColor, loc.T("ui.report.series_fps"), "FPS", "F0", 1.6f);
                break;

            case ReportChartTab.FrameTime when data.HasFrameData:
                plot.Axes.Left.Label.Text = loc.T("ui.report.axis_frametime_ms");
                AddCurve(plot, "frametime", data.FrameTimesSeconds, data.FrameTimesMs,
                    PlotThemeHelper.FrameTimeColor, loc.T("ui.report.series_frametime"), "ms", "F1", 1.6f);
                break;

            case ReportChartTab.Utilization:
                plot.Axes.Left.Label.Text = loc.T("ui.report.axis_percent");
                AddExtendedSeries(plot, data, loc, "cpu.load_percent", "%", "F0");
                AddExtendedSeries(plot, data, loc, "gpu.0.load_percent", "%", "F0");
                AddExtendedSeries(plot, data, loc, "memory.physical_used_percent", "%", "F0");
                break;

            case ReportChartTab.Temperature:
                plot.Axes.Left.Label.Text = loc.T("ui.report.axis_temp_c");
                AddExtendedSeries(plot, data, loc, "cpu.temperature_c", "°C", "F1");
                AddExtendedSeries(plot, data, loc, "gpu.0.temperature_c", "°C", "F1");
                AddExtendedSeries(plot, data, loc, "gpu.0.hotspot_c", "°C", "F1");
                AddExtendedSeries(plot, data, loc, "disk.nvme_temperature_c", "°C", "F1");
                break;

            case ReportChartTab.Clock:
                plot.Axes.Left.Label.Text = loc.T("ui.report.axis_clock_mhz");
                AddExtendedSeries(plot, data, loc, "cpu.effective_mhz", "MHz", "F0");
                AddExtendedSeries(plot, data, loc, "gpu.0.core_mhz", "MHz", "F0");
                break;

            case ReportChartTab.Power:
                plot.Axes.Left.Label.Text = loc.T("ui.report.axis_power_w");
                foreach (ExtendedSensorSeries power in data.SystemPowerSeries)
                {
                    AddCurve(plot, "system.power", power.TimesSeconds, power.Values, Color.FromHex("#FB7185"),
                        SensorMetadataHelper.GetDisplayName(loc, power.SensorId), "W", "F1", 1.8f);
                }

                if (data.HasGpuWatts)
                {
                    AddCurve(plot, "gpu.0.power", data.TelemetryTimesSeconds, data.GpuWatts,
                        PlotThemeHelper.GpuPowerColor, loc.T("ui.report.series_gpu_power"), "W", "F1", 1.7f);
                }
                else
                {
                    AddExtendedSeries(plot, data, loc, "gpu.0.tbp_watts", "W", "F1", loc.T("ui.report.series_gpu_power"), "gpu.0.power");
                }

                if (data.HasCpuWatts)
                {
                    AddCurve(plot, "cpu.package_watts", data.TelemetryTimesSeconds, data.CpuWatts,
                        PlotThemeHelper.CpuPowerColor, loc.T("ui.report.series_cpu_power"), "W", "F1", 1.7f);
                }
                else
                {
                    AddExtendedSeries(plot, data, loc, "cpu.package_watts", "W", "F1", loc.T("ui.report.series_cpu_power"));
                }
                break;
        }

        if (_plottedCurves.Count > 0)
            _crosshair = PlotThemeHelper.AddSyncedCrosshair(plot);

        plot.Font.Automatic();
        ApplyVisibleBoundsAndRefresh();
    }

    private void OnSeriesVisibilityChanged()
    {
        if (_subscribedVm is null)
            return;

        for (int i = 0; i < _plottedCurves.Count; i++)
            _plottedCurves[i].Scatter.IsVisible = _subscribedVm.IsSeriesVisible(_plottedCurves[i].Key);

        if (double.IsFinite(_lastHoverX))
            UpdateCrosshairReadout(_lastHoverX);

        ApplyVisibleBoundsAndRefresh();
    }

    private void ApplyVisibleBoundsAndRefresh()
    {
        if (_subscribedVm is null)
            return;

        ComputeDataBounds(out double maxX, out double maxY);
        bool isPercentTab = _subscribedVm.SelectedChartTab == ReportChartTab.Utilization;
        _defaultLimits = PlotThemeHelper.ApplyNonNegativeBounds(ReportPlot.Plot, maxX, maxY, isPercentTab);
        ReportPlot.Refresh();
    }

    private void ComputeDataBounds(out double maxX, out double maxY)
    {
        maxX = 0;
        maxY = 0;
        bool hasVisible = false;
        for (int c = 0; c < _plottedCurves.Count; c++)
        {
            if (!_plottedCurves[c].Scatter.IsVisible)
                continue;

            hasVisible = true;
            double[] xs = _plottedCurves[c].Xs;
            double[] ys = _plottedCurves[c].Ys;
            if (xs.Length > 0 && double.IsFinite(xs[^1]) && xs[^1] > maxX)
                maxX = xs[^1];
            for (int i = 0; i < ys.Length; i++)
            {
                if (double.IsFinite(ys[i]) && ys[i] > maxY)
                    maxY = ys[i];
            }
        }

        if (!hasVisible)
        {
            // Keep grid bounds stable if all lines are temporarily toggled off
            for (int c = 0; c < _plottedCurves.Count; c++)
            {
                double[] xs = _plottedCurves[c].Xs;
                double[] ys = _plottedCurves[c].Ys;
                if (xs.Length > 0 && double.IsFinite(xs[^1]) && xs[^1] > maxX)
                    maxX = xs[^1];
                for (int i = 0; i < ys.Length; i++)
                {
                    if (double.IsFinite(ys[i]) && ys[i] > maxY)
                        maxY = ys[i];
                }
            }
        }
    }

    private void AddExtendedSeries(
        Plot plot,
        LoadedSessionData data,
        LocalizationManager loc,
        string sensorId,
        string unit,
        string format,
        string? labelOverride = null,
        string? seriesKeyOverride = null)
    {
        ExtendedSensorSeries? series = data.FindPlottableSeries(sensorId);
        if (series is null)
            return;

        string label = labelOverride ?? SensorMetadataHelper.GetDisplayName(loc, sensorId);
        AddCurve(plot, seriesKeyOverride ?? sensorId, series.TimesSeconds, series.Values, Color.FromHex(series.ColorHex), label, unit, format, 1.7f);
    }

    private void AddCurve(
        Plot plot,
        string seriesKey,
        double[] xs,
        double[] ys,
        Color color,
        string label,
        string unit,
        string format,
        float lineWidth)
    {
        var (scatter, cleanX, cleanY) = PlotThemeHelper.AddFiniteScatter(plot, xs, ys, color, label, plot.Axes.Left, lineWidth);
        scatter.IsVisible = _subscribedVm?.IsSeriesVisible(seriesKey) ?? true;
        if (cleanX.Length > 0)
            _plottedCurves.Add((seriesKey, scatter, label, unit, format, cleanX, cleanY));
    }

    private void OnPlotPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_subscribedVm is null || _crosshair is null || _plottedCurves.Count == 0 || !_subscribedVm.HasChartData)
            return;

        double targetX = PlotThemeHelper.GetPlotXCoordinate(ReportPlot, e.GetPosition(ReportPlot));
        if (!double.IsFinite(targetX))
            return;

        _lastHoverX = targetX;
        UpdateCrosshairReadout(targetX);
        ReportPlot.Refresh();
    }

    private void UpdateCrosshairReadout(double targetX)
    {
        if (_subscribedVm is null || _crosshair is null)
            return;

        bool anyVisible = false;
        var sb = new StringBuilder();
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"{targetX:F1}s"));
        for (int i = 0; i < _plottedCurves.Count; i++)
        {
            var curve = _plottedCurves[i];
            if (!curve.Scatter.IsVisible || targetX < curve.Xs[0] || targetX > curve.Xs[^1])
                continue;

            int idx = PlotThemeHelper.FindNearestIndex(curve.Xs, targetX);
            if (idx >= 0 && idx < curve.Ys.Length && double.IsFinite(curve.Ys[idx]))
            {
                anyVisible = true;
                string val = curve.Ys[idx].ToString(curve.Format, CultureInfo.InvariantCulture);
                sb.Append("  ·  ").Append(curve.Label).Append(": ").Append(val);
                if (!string.IsNullOrEmpty(curve.Unit))
                    sb.Append(' ').Append(curve.Unit);
            }
        }

        _crosshair.X = targetX;
        _crosshair.IsVisible = anyVisible;
        _subscribedVm.HoverReadoutText = anyVisible ? sb.ToString() : string.Empty;
    }

    private void OnPlotPointerExited(object? sender, PointerEventArgs e)
    {
        _lastHoverX = double.NaN;
        if (_crosshair is { IsVisible: true })
        {
            _crosshair.IsVisible = false;
            ReportPlot.Refresh();
        }
        if (_subscribedVm is not null)
            _subscribedVm.HoverReadoutText = string.Empty;
    }

    private void ResetZoom()
    {
        ReportPlot.Plot.Axes.SetLimits(_defaultLimits);
        ReportPlot.Refresh();
    }

    private async void OnOpenReportFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ReportsViewModel vm)
            return;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;

        IReadOnlyList<IStorageFile> picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = vm.Loc.T("ui.report.file_picker_title"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("OpenPerf Report") { Patterns = ["*.report.json", "*.json"] },
                FilePickerFileTypes.All
            ]
        });

        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { Length: > 0 } localPath)
            await vm.LoadReportFileAsync(localPath);
    }

    private void OnDeleteHistoryItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReportListEntry entry } && DataContext is ReportsViewModel vm)
            _ = vm.DeleteReportAsync(entry);
    }
}
