using System.Text.Json.Serialization;
using OpenPerf.Core.Localization;
using OpenPerf.Core.ProcessFilter;

namespace OpenPerf.Core.Models;

[Flags]
public enum RecordingFormats { Csv = 1, Sqlite = 2, Both = Csv | Sqlite }

public sealed record MonitorConfig(
    int SensorIntervalMs = 1500,
    int FramePollIntervalMs = 8,
    int OverlayRefreshHz = 4,
    bool EnableGpuPowerPolling = false,
    bool EnableOverlay = true,
    bool EnableHotkeys = true,
    bool ForceSimulatedFrames = false,
    uint TargetProcessId = 0,
    RecordingFormats RecordingFormats = RecordingFormats.Both,
    string? RecordingDirectory = null,
    string? CpuPackagePowerCounterPath = null,
    string Locale = "auto",
    int OverlayRefreshIntervalMs = 2000,
    bool OverlayGameWindowsOnly = true,
    bool EnablePawnIoCpuTemp = false,
    double SystemBaseOverheadWatts = 45.0,
    double PsuEfficiency = 0.88,
    double CarbonIntensityKgPerKwh = 0.5366,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? ElectricityPricePerKwh = 0.60,
    SensorSubscriptionMask RecordingSensors = SensorSubscriptionMask.Default,
    bool EnablePawnIoHardwareSensors = false,
    int MotherboardPumpChannel = -1,
    bool AutoRecordOnGameStart = true,
    bool AutoOpenReportOnExit = true,
    int AutoStartDelaySeconds = 5,
    int AutoStopGraceSeconds = 15,
    ProcessFilterConfig? ProcessFilter = null,
    string? ReportUiExecutablePath = null,
    OsdSensorMask OsdSensors = OsdSensorMask.Default,
    OverlayCorner OverlayCorner = OverlayCorner.TopCenter,
    OverlayFontSize OverlayFontSize = OverlayFontSize.Medium,
    bool EnableOsdPixelShift = false)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(SensorIntervalMs, 1000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SensorIntervalMs, 60_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(FramePollIntervalMs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(FramePollIntervalMs, 100);
        ArgumentOutOfRangeException.ThrowIfLessThan(OverlayRefreshHz, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(OverlayRefreshHz, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(OverlayRefreshIntervalMs, 250);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(OverlayRefreshIntervalMs, 10_000);
        if (RecordingFormats is not (RecordingFormats.Csv or RecordingFormats.Sqlite or RecordingFormats.Both))
            throw new ArgumentOutOfRangeException(nameof(RecordingFormats));
        if (RecordingDirectory is not null && !Path.IsPathFullyQualified(RecordingDirectory))
            throw new ArgumentException("RecordingDirectory must be an absolute path.", nameof(RecordingDirectory));
        if (!LocalizationService.IsLocaleSupported(Locale))
            throw new ArgumentException("Unsupported locale.", nameof(Locale));
        ValidateNumber(SystemBaseOverheadWatts, 0, double.MaxValue, nameof(SystemBaseOverheadWatts));
        ValidateNumber(PsuEfficiency, double.Epsilon, 1, nameof(PsuEfficiency));
        ValidateNumber(CarbonIntensityKgPerKwh, 0, double.MaxValue, nameof(CarbonIntensityKgPerKwh));
        if (ElectricityPricePerKwh is { } price)
            ValidateNumber(price, 0, double.MaxValue, nameof(ElectricityPricePerKwh));
        if ((RecordingSensors & ~SensorSubscriptionMask.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(RecordingSensors));
        if (MotherboardPumpChannel is < -1 or > 7)
            throw new ArgumentOutOfRangeException(nameof(MotherboardPumpChannel));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(AutoStartDelaySeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(AutoStopGraceSeconds);
        if (ReportUiExecutablePath is not null && !Path.IsPathFullyQualified(ReportUiExecutablePath))
            throw new ArgumentException("ReportUiExecutablePath must be an absolute path.", nameof(ReportUiExecutablePath));
        if ((OsdSensors & ~OsdSensorMask.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(OsdSensors));
        if (!Enum.IsDefined(OverlayCorner))
            throw new ArgumentOutOfRangeException(nameof(OverlayCorner));
        if (!Enum.IsDefined(OverlayFontSize))
            throw new ArgumentOutOfRangeException(nameof(OverlayFontSize));
        ProcessFilter?.Validate();
    }

    private static void ValidateNumber(double value, double min, double max, string property)
    {
        if (!double.IsFinite(value) || value < min || value > max)
            throw new ArgumentOutOfRangeException(property);
    }
}
