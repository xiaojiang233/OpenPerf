using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;

namespace OpenPerf.UI.Models;

public sealed class HardwareSpecRow
{
    public required string Label { get; init; }
    public required string Value { get; init; }
}

public sealed class TelemetryMetricLine
{
    public required string Label { get; init; }
    public required string Value { get; init; }
}

public sealed class LiveGpuCardItem
{
    public required string Name { get; init; }
    public required string PrimaryBadge { get; init; }
    public required bool IsPrimary { get; init; }
    public bool HasLoadPercent { get; init; }
    public double LoadPercent { get; init; }
    public string LoadPercentText { get; init; } = string.Empty;
    public required IReadOnlyList<TelemetryMetricLine> Metrics { get; init; }
}

public sealed class LiveFanItem
{
    public required string Label { get; init; }
    public required string RpmText { get; init; }
}

public sealed class OsdPreviewSegment
{
    public bool ShowDivider { get; init; }
    public Thickness DividerMargin { get; init; }
    public double DividerHeight { get; init; }
    public required string Text { get; init; }
    public required string ColorHex { get; init; }
    public double FontSize { get; init; }
    public FontWeight FontWeight { get; init; }
    public Thickness TextMargin { get; init; }
}

public sealed partial class OsdCornerOption : ObservableObject
{
    public OsdCornerOption(OverlayCorner corner, string labelKey, string label)
    {
        Corner = corner;
        LabelKey = labelKey;
        _label = label;
    }

    public OverlayCorner Corner { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;
}

public sealed partial class OsdFontSizeOption : ObservableObject
{
    public OsdFontSizeOption(OverlayFontSize size, string labelKey, string label)
    {
        Size = size;
        LabelKey = labelKey;
        _label = label;
    }

    public OverlayFontSize Size { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;
}

public sealed partial class OsdSensorOption : ObservableObject
{
    public OsdSensorOption(OsdSensorMask flag, string labelKey, string label, bool isEnabled)
    {
        Flag = flag;
        LabelKey = labelKey;
        _label = label;
        _isEnabled = isEnabled;
    }

    public OsdSensorMask Flag { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;

    [ObservableProperty]
    private bool _isEnabled;
}

public sealed partial class FilterModeOption : ObservableObject
{
    public FilterModeOption(FilterMode mode, string labelKey, string label)
    {
        Mode = mode;
        LabelKey = labelKey;
        _label = label;
    }

    public FilterMode Mode { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;
}

public sealed class GameRuleItem
{
    public required string ProgramName { get; init; }
    public required string ExecutablePath { get; init; }
    public required bool MatchByFileNameFallback { get; init; }
    public required bool IncludeChildProcesses { get; init; }

    public ProcessFilterRule ToModel() =>
        new(ExecutablePath, MatchByFileNameFallback, IncludeChildProcesses);

    public static GameRuleItem FromModel(ProcessFilterRule rule) => new()
    {
        ProgramName = Path.GetFileName(rule.ExecutablePath.Replace('\\', '/')),
        ExecutablePath = rule.ExecutablePath,
        MatchByFileNameFallback = rule.MatchByFileNameFallback,
        IncludeChildProcesses = rule.IncludeChildProcesses
    };
}

public sealed partial class ReportListEntry : ObservableObject
{
    public ReportListEntry(ReportListItem item, string formattedDate, string formattedDuration, string averageFpsText)
    {
        Item = item;
        _formattedDate = formattedDate;
        _formattedDuration = formattedDuration;
        _averageFpsText = averageFpsText;
    }

    public ReportListItem Item { get; }
    public Guid ReportId => Item.ReportId;
    public string DisplayName => Item.DisplayName;
    public DateTimeOffset EndedUtc => Item.EndedUtc;
    public string ReportPath => Item.ReportPath;

    [ObservableProperty]
    private string _formattedDate;

    [ObservableProperty]
    private string _formattedDuration;

    [ObservableProperty]
    private string _averageFpsText;
}

public sealed class FpsBandItem
{
    public required string RangeLabel { get; init; }
    public required double Percent { get; init; }
    public required string PercentText { get; init; }
    public required string BarColorHex { get; init; }
    public double BarWidth { get; init; }
}

public sealed class ReportSensorRow
{
    public required string SensorId { get; init; }
    public required string DisplayName { get; init; }
    public required string Unit { get; init; }
    public required string MinText { get; init; }
    public required string AvgText { get; init; }
    public required string MaxText { get; init; }
}

public sealed class ReportFrameMetricChip
{
    public required string Label { get; init; }
    public required string Value { get; init; }
}

public sealed class ReportInsightItem
{
    public required string Text { get; init; }
    public required string AccentHex { get; init; }
    public required string BgHex { get; init; }
}

public sealed class ReportHardwareGroupCard
{
    public required string Title { get; init; }
    public required string AccentHex { get; init; }
    public required string SensorColLabel { get; init; }
    public required string MinColLabel { get; init; }
    public required string AvgColLabel { get; init; }
    public required string MaxColLabel { get; init; }
    public required IReadOnlyList<ReportSensorRow> Rows { get; init; }
}

public sealed record SmoothnessAssessment(
    string GradeCode,
    string Label,
    string Description,
    string AccentHex,
    string BgHex);

public sealed record ExtendedSensorSeries(
    string SensorId,
    string Unit,
    string ColorHex,
    double[] TimesSeconds,
    double[] Values);

public sealed record LoadedSessionData(
    string SourcePath,
    string FormatKey,
    SessionSummary Summary,
    double[] FrameTimesSeconds,
    double[] FrameTimesMs,
    double[] InstantFps,
    double[] TelemetryTimesSeconds,
    double[] CpuWatts,
    double[] GpuWatts,
    double[] BatteryNetWatts,
    double[] BatteryPercent,
    double[] CumulativeEnergyMwh,
    string PrimaryEnergyLabelKey,
    IReadOnlyList<ExtendedSensorSeries> ExtendedSeries)
{
    public bool HasFrameData => FrameTimesSeconds.Length > 0;
    public bool HasTelemetryData => TelemetryTimesSeconds.Length > 0;
    public bool HasCpuWatts => HasFiniteSample(CpuWatts);
    public bool HasGpuWatts => HasFiniteSample(GpuWatts);
    public bool HasBatteryWatts => HasFiniteSample(BatteryNetWatts);
    public bool HasExtendedSeries => ExtendedSeries.Count > 0;

    public IEnumerable<ExtendedSensorSeries> SystemPowerSeries => ExtendedSeries.Where(series =>
        (series.SensorId is "system.estimated_wall_watts" or "system.input_watts") && HasPlottableSamples(series));

    public ExtendedSensorSeries? FindPlottableSeries(string sensorId) => ExtendedSeries.FirstOrDefault(series =>
        series.SensorId.Equals(sensorId, StringComparison.Ordinal) && HasPlottableSamples(series));

    private static bool HasPlottableSamples(ExtendedSensorSeries series)
    {
        int length = Math.Min(series.TimesSeconds.Length, series.Values.Length);
        for (int i = 0; i < length; i++)
        {
            if (double.IsFinite(series.TimesSeconds[i]) && double.IsFinite(series.Values[i]))
                return true;
        }
        return false;
    }

    private static bool HasFiniteSample(double[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (double.IsFinite(values[i]))
                return true;
        }
        return false;
    }
}

public sealed partial class LocaleOption : ObservableObject
{
    public LocaleOption(string code, string labelKey, string label)
    {
        Code = code;
        LabelKey = labelKey;
        _label = label;
    }

    public string Code { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;
}

public sealed partial class RecordingFormatOption : ObservableObject
{
    public RecordingFormatOption(RecordingFormats format, string labelKey, string label)
    {
        Format = format;
        LabelKey = labelKey;
        _label = label;
    }

    public RecordingFormats Format { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;
}

public sealed partial class PumpChannelOption : ObservableObject
{
    public PumpChannelOption(int channel, string? labelKey, string label)
    {
        Channel = channel;
        LabelKey = labelKey;
        _label = label;
    }

    public int Channel { get; }
    public string? LabelKey { get; }

    [ObservableProperty]
    private string _label;
}

public sealed partial class ThirdPartyLicenseItem : ObservableObject
{
    public ThirdPartyLicenseItem(string name, string versionOrScope, string licenseBadge, string roleKey, string role, string url)
    {
        Name = name;
        VersionOrScope = versionOrScope;
        LicenseBadge = licenseBadge;
        RoleKey = roleKey;
        _role = role;
        Url = url;
    }

    public string Name { get; }
    public string VersionOrScope { get; }
    public string LicenseBadge { get; }
    public string RoleKey { get; }
    public string Url { get; }

    [ObservableProperty]
    private string _role;
}

public sealed partial class ReportChartSeriesToggle : ObservableObject
{
    public ReportChartSeriesToggle(string seriesKey, string label, string colorHex, bool isVisible = true)
    {
        SeriesKey = seriesKey;
        _label = label;
        ColorHex = colorHex;
        _isVisible = isVisible;
    }

    public string SeriesKey { get; }
    public string ColorHex { get; }

    [ObservableProperty]
    private string _label;

    [ObservableProperty]
    private bool _isVisible;
}
