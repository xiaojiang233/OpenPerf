using System.Globalization;
using System.Text;
using OpenPerf.Core.Reporting;
using OpenPerf.UI.Converters;
using OpenPerf.UI.Models;

namespace OpenPerf.UI.Services;

/// <summary>Shared GamePP-style report calculations: smoothness grading, FPS band distribution, hardware grouping, and bottleneck/thermal insights.</summary>
public static class ReportAnalyticsHelper
{
    public static SmoothnessAssessment? EvaluateSmoothness(LocalizationManager loc, ReportFrameStatistics frames)
    {
        double avg = frames.AverageFps;
        if (!double.IsFinite(avg) || avg <= 0)
            return null;

        double low1 = frames.OnePercentLowFps;

        if ((avg >= 90 && (!double.IsFinite(low1) || low1 >= 55)) ||
            (avg >= 240 && (!double.IsFinite(low1) || low1 >= 45)))
            return new("S", loc.T("ui.report.grade_s"), loc.T("ui.report.grade_desc"), "#10B981", "#1E10B981");

        if (avg >= 60 && (!double.IsFinite(low1) || low1 >= 30))
            return new("A", loc.T("ui.report.grade_a"), loc.T("ui.report.grade_desc"), "#22D3EE", "#1E22D3EE");

        if ((avg >= 40 && (!double.IsFinite(low1) || low1 >= 20)) || avg >= 50)
            return new("B", loc.T("ui.report.grade_b"), loc.T("ui.report.grade_desc"), "#3B82F6", "#1E3B82F6");

        if (avg >= 28)
            return new("C", loc.T("ui.report.grade_c"), loc.T("ui.report.grade_desc"), "#F59E0B", "#1EF59E0B");

        return new("D", loc.T("ui.report.grade_d"), loc.T("ui.report.grade_desc"), "#EF4444", "#1EEF4444");
    }

    public static IReadOnlyList<FpsBandItem> BuildFpsDistribution(
        FpsBand[]? bands,
        double totalBarWidth,
        double minVisiblePercent = 0.2)
    {
        if (bands is null || bands.Length == 0)
            return Array.Empty<FpsBandItem>();

        var visible = new List<(string Label, string ColorHex, double Percent)>(bands.Length);
        double visibleSum = 0;
        foreach (FpsBand band in bands)
        {
            if (!double.IsFinite(band.TimePercent) || band.TimePercent < minVisiblePercent)
                continue;

            (string label, string colorHex) = ClassifyFpsBand(band);
            visible.Add((label, colorHex, band.TimePercent));
            visibleSum += band.TimePercent;
        }

        if (visible.Count == 0 || visibleSum <= 0)
            return Array.Empty<FpsBandItem>();

        var items = new List<FpsBandItem>(visible.Count);
        foreach ((string label, string colorHex, double pct) in visible)
        {
            double width = Math.Max(4.0, Math.Round(totalBarWidth * (pct / visibleSum), 1));
            items.Add(new FpsBandItem
            {
                RangeLabel = label,
                Percent = pct,
                PercentText = pct >= 10
                    ? string.Create(CultureInfo.InvariantCulture, $"{pct:F0}%")
                    : string.Create(CultureInfo.InvariantCulture, $"{pct:F1}%"),
                BarColorHex = colorHex,
                BarWidth = width
            });
        }
        return items;
    }

    public static (string Label, string ColorHex) ClassifyFpsBand(FpsBand band) =>
        (band.MinInclusive, band.MaxExclusive) switch
        {
            (null, double max) when max <= 35 => ("< 30", "#EF4444"),
            (double min, double max) when min >= 25 && max <= 65 => ("30–60", "#F59E0B"),
            (double min, double max) when min >= 55 && max <= 125 => ("60–120", "#10B981"),
            (double min, double max) when min >= 115 && max <= 170 => ("120–165", "#22D3EE"),
            (double min, null) when min >= 160 => ("165+", "#A78BFA"),
            (null, double max) => string.Create(CultureInfo.InvariantCulture, $"< {max:F0}") switch { var l => (l, "#EF4444") },
            (double min, null) => string.Create(CultureInfo.InvariantCulture, $"{min:F0}+") switch { var l => (l, "#A78BFA") },
            (double min, double max) => string.Create(CultureInfo.InvariantCulture, $"{min:F0}–{max:F0}") switch { var l => (l, "#22D3EE") },
            _ => ("FPS", "#3B82F6")
        };

    public static IReadOnlyList<ReportInsightItem> BuildInsights(LocalizationManager loc, GamePerformanceReport report)
    {
        var items = new List<ReportInsightItem>(3);
        Dictionary<string, MetricStatistics> sensors = report.Sensors;

        if (TryGetValid(sensors, "gpu.0.load_percent", out MetricStatistics gpuLoad))
        {
            if (gpuLoad.Avg >= 88)
                items.Add(new() { Text = loc.T("ui.report.insight_gpu_bound"), AccentHex = "#10B981", BgHex = "#1E10B981" });
            else if (TryGetValid(sensors, "cpu.max_core_load_percent", out MetricStatistics cpuMaxCore) && cpuMaxCore.Avg >= 85 && gpuLoad.Avg < 72)
                items.Add(new() { Text = loc.T("ui.report.insight_cpu_bound"), AccentHex = "#F59E0B", BgHex = "#1EF59E0B" });
        }

        double maxThermal = double.NaN;
        foreach (string key in new[] { "cpu.temperature_c", "gpu.0.temperature_c", "gpu.0.hotspot_c" })
        {
            if (TryGetValid(sensors, key, out MetricStatistics t) && double.IsFinite(t.Max))
                maxThermal = double.IsFinite(maxThermal) ? Math.Max(maxThermal, t.Max) : t.Max;
        }
        if (double.IsFinite(maxThermal))
        {
            if (maxThermal >= 88)
                items.Add(new() { Text = loc.T("ui.report.insight_thermal_warn"), AccentHex = "#EF4444", BgHex = "#1EEF4444" });
            else
                items.Add(new() { Text = loc.T("ui.report.insight_thermal_good"), AccentHex = "#10B981", BgHex = "#1E10B981" });
        }

        double avg = report.Frames.AverageFps;
        double low1 = report.Frames.OnePercentLowFps;
        double p99 = report.Frames.P99FrameTimeMs;
        if (double.IsFinite(low1) && low1 >= 60)
            items.Add(new() { Text = loc.T("ui.report.insight_frame_stable"), AccentHex = "#22D3EE", BgHex = "#1E22D3EE" });
        else if ((double.IsFinite(low1) && low1 < 35 && avg >= 40) ||
                 (double.IsFinite(p99) && p99 > 45.0 && (!double.IsFinite(low1) || low1 < 50)))
            items.Add(new() { Text = loc.T("ui.report.insight_stutter_warn"), AccentHex = "#F59E0B", BgHex = "#1EF59E0B" });
        else if (double.IsFinite(avg) && avg >= 60 && double.IsFinite(low1) && low1 / avg >= 0.7)
            items.Add(new() { Text = loc.T("ui.report.insight_frame_stable"), AccentHex = "#22D3EE", BgHex = "#1E22D3EE" });

        return items;
    }

    public static string BuildPlatformSummaryText(GameHardware? hardware)
    {
        if (hardware is null)
            return string.Empty;

        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(hardware.CpuModel) && !string.Equals(hardware.CpuModel, "Unknown", StringComparison.OrdinalIgnoreCase))
            parts.Add(hardware.CpuModel.Trim());

        if (!string.IsNullOrWhiteSpace(hardware.PrimaryGpuModel))
        {
            string cap = MetricFormatter.FormatMemoryCapacityGb(hardware.PrimaryGpuMemoryBytes, "");
            string gpu = cap.Length > 0
                ? $"{hardware.PrimaryGpuModel.Trim()} ({cap})"
                : hardware.PrimaryGpuModel.Trim();
            parts.Add(gpu);
        }

        string ramCap = MetricFormatter.FormatMemoryCapacityGb(hardware.TotalRamBytes, "");
        if (ramCap.Length > 0)
            parts.Add($"{ramCap} RAM");

        if (!string.IsNullOrWhiteSpace(hardware.OsVersion) && hardware.OsVersion.Contains("26300", StringComparison.Ordinal))
            parts.Add("Windows 11");
        else if (!string.IsNullOrWhiteSpace(hardware.OsVersion))
            parts.Add(hardware.OsVersion);

        return string.Join("  ·  ", parts);
    }

    public static IReadOnlyList<ReportHardwareGroupCard> BuildHardwareGroups(LocalizationManager loc, GamePerformanceReport report)
    {
        Dictionary<string, MetricStatistics> sensors = report.Sensors;
        var groups = new List<ReportHardwareGroupCard>(4);
        string colMetric = loc.T("ui.report.sensor_col");
        string colMin = loc.T("ui.report.minimum");
        string colAvg = loc.T("ui.report.average");
        string colMax = loc.T("ui.report.maximum");

        var cpuRows = new List<ReportSensorRow>();
        AddSensorRow(cpuRows, loc, sensors, "cpu.load_percent");
        AddSensorRow(cpuRows, loc, sensors, "cpu.max_core_load_percent");
        AddSensorRow(cpuRows, loc, sensors, "cpu.effective_mhz");
        AddSensorRow(cpuRows, loc, sensors, "cpu.temperature_c");
        AddSensorRow(cpuRows, loc, sensors, "cpu.package_watts");
        if (cpuRows.Count > 0)
            groups.Add(new() { Title = loc.T("ui.report.group_cpu"), AccentHex = "#3B82F6", SensorColLabel = colMetric, MinColLabel = colMin, AvgColLabel = colAvg, MaxColLabel = colMax, Rows = cpuRows });

        var gpuRows = new List<ReportSensorRow>();
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.load_percent");
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.core_mhz");
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.memory_mhz");
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.temperature_c");
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.hotspot_c");
        AddMemoryMbRow(gpuRows, loc, sensors, "gpu.0.memory_used_mb");
        if (!AddSensorRow(gpuRows, loc, sensors, "gpu.0.tbp_watts"))
            AddSensorRow(gpuRows, loc, sensors, "gpu.0.watts");
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.fan_rpm");
        AddSensorRow(gpuRows, loc, sensors, "gpu.0.fan_percent");
        if (gpuRows.Count > 0)
            groups.Add(new() { Title = loc.T("ui.report.group_gpu"), AccentHex = "#10B981", SensorColLabel = colMetric, MinColLabel = colMin, AvgColLabel = colAvg, MaxColLabel = colMax, Rows = gpuRows });

        var memDiskRows = new List<ReportSensorRow>();
        AddSensorRow(memDiskRows, loc, sensors, "memory.physical_used_gb");
        AddSensorRow(memDiskRows, loc, sensors, "memory.physical_used_percent");
        AddMemoryMbRow(memDiskRows, loc, sensors, "memory.game_working_set_mb");
        AddSensorRow(memDiskRows, loc, sensors, "disk.nvme_temperature_c");
        AddSensorRow(memDiskRows, loc, sensors, "disk.read_mb_per_second");
        AddSensorRow(memDiskRows, loc, sensors, "disk.write_mb_per_second");
        AddSensorRow(memDiskRows, loc, sensors, "disk.active_percent");
        if (memDiskRows.Count > 0)
            groups.Add(new() { Title = loc.T("ui.report.group_memory_disk"), AccentHex = "#A78BFA", SensorColLabel = colMetric, MinColLabel = colMin, AvgColLabel = colAvg, MaxColLabel = colMax, Rows = memDiskRows });

        var powerCoolRows = new List<ReportSensorRow>();
        if (!AddSensorRow(powerCoolRows, loc, sensors, "system.estimated_wall_watts"))
            AddSensorRow(powerCoolRows, loc, sensors, "system.input_watts");
        AddSensorRow(powerCoolRows, loc, sensors, "network.receive_kb_per_second");
        AddSensorRow(powerCoolRows, loc, sensors, "network.send_kb_per_second");
        AddSensorRow(powerCoolRows, loc, sensors, "battery.net_watts");
        AddSensorRow(powerCoolRows, loc, sensors, "battery.percent");
        for (int ch = 0; ch < 8; ch++)
        {
            string fanId = $"motherboard.fan.{ch}.rpm";
            if (TryGetValid(sensors, fanId, out MetricStatistics stat) &&
                stat.Avg is >= 0 and <= 20_000 &&
                (!double.IsFinite(stat.Max) || stat.Max <= 25_000))
            {
                AddSensorRow(powerCoolRows, loc, sensors, fanId);
            }
        }
        if (powerCoolRows.Count > 0)
            groups.Add(new() { Title = loc.T("ui.report.group_power_cooling"), AccentHex = "#F59E0B", SensorColLabel = colMetric, MinColLabel = colMin, AvgColLabel = colAvg, MaxColLabel = colMax, Rows = powerCoolRows });

        return groups;
    }

    public static string BuildCopySummaryText(LocalizationManager loc, GamePerformanceReport report)
    {
        var sb = new StringBuilder();
        sb.Append(report.GameDisplayName);
        if (double.IsFinite(report.DurationSeconds))
            sb.Append(" (").Append(MetricFormatter.FormatDuration(report.DurationSeconds, "")).Append(')');
        sb.AppendLine();

        string platform = BuildPlatformSummaryText(report.Hardware);
        if (platform.Length > 0)
            sb.AppendLine(platform);

        ReportFrameStatistics f = report.Frames;
        if (double.IsFinite(f.AverageFps))
            sb.Append(loc.T("ui.report.avg_fps")).Append(": ").Append(f.AverageFps.ToString("F0", CultureInfo.InvariantCulture)).Append(" FPS");
        if (double.IsFinite(f.OnePercentLowFps))
            sb.Append(" | ").Append(loc.T("ui.report.low_1_percent")).Append(": ").Append(f.OnePercentLowFps.ToString("F0", CultureInfo.InvariantCulture)).Append(" FPS");
        if (double.IsFinite(f.PointOnePercentLowFps))
            sb.Append(" | ").Append(loc.T("ui.report.low_01_percent")).Append(": ").Append(f.PointOnePercentLowFps.ToString("F0", CultureInfo.InvariantCulture)).Append(" FPS");
        if (double.IsFinite(f.P99FrameTimeMs))
            sb.Append(" | ").Append(loc.T("ui.report.p99_ft")).Append(": ").Append(f.P99FrameTimeMs.ToString("F1", CultureInfo.InvariantCulture)).Append(" ms");
        sb.AppendLine();

        if (double.IsFinite(report.Energy.Consumption.ConsumedEnergyKwh))
        {
            sb.Append(loc.T("ui.report.energy_kwh")).Append(": ")
              .Append(MetricFormatter.FormatKwh(report.Energy.Consumption.ConsumedEnergyKwh, ""));
            if (double.IsFinite(report.Energy.Consumption.EstimatedCo2Grams) || double.IsFinite(report.Energy.Consumption.EstimatedCo2Kg))
                sb.Append(" | ").Append(loc.T("ui.report.co2_grams")).Append(": ")
                  .Append(MetricFormatter.FormatCo2(report.Energy.Consumption.EstimatedCo2Grams, report.Energy.Consumption.EstimatedCo2Kg, ""));
            sb.AppendLine();
        }

        foreach (ReportHardwareGroupCard group in BuildHardwareGroups(loc, report))
        {
            sb.AppendLine($"[{group.Title}]");
            foreach (ReportSensorRow row in group.Rows)
                sb.AppendLine($"  {row.DisplayName}: Min {row.MinText} / Avg {row.AvgText} / Max {row.MaxText}");
        }

        return sb.ToString().TrimEnd();
    }

    public static bool TryGetValid(
        Dictionary<string, MetricStatistics> sensors,
        string sensorId,
        out MetricStatistics stat)
    {
        if (sensors.TryGetValue(sensorId, out stat) && stat.SampleCount > 0 && double.IsFinite(stat.Avg))
            return true;

        stat = default;
        return false;
    }

    public static ReportSensorRow CreateFormattedRow(LocalizationManager loc, string sensorId, MetricStatistics stat)
    {
        string unit = SensorMetadataHelper.InferUnit(sensorId);
        string fmt = unit is "%" or "RPM" or "MHz" ? "F0" : "F1";
        string suffix = string.IsNullOrEmpty(unit) ? "" : " " + unit;
        return new ReportSensorRow
        {
            SensorId = sensorId,
            DisplayName = SensorMetadataHelper.GetDisplayName(loc, sensorId),
            Unit = unit,
            MinText = MetricFormatter.FormatDouble(stat.Min, fmt, suffix, ""),
            AvgText = MetricFormatter.FormatDouble(stat.Avg, fmt, suffix, ""),
            MaxText = MetricFormatter.FormatDouble(stat.Max, fmt, suffix, "")
        };
    }

    private static bool AddSensorRow(
        List<ReportSensorRow> dest,
        LocalizationManager loc,
        Dictionary<string, MetricStatistics> sensors,
        string sensorId)
    {
        if (!TryGetValid(sensors, sensorId, out MetricStatistics stat))
            return false;

        dest.Add(CreateFormattedRow(loc, sensorId, stat));
        return true;
    }

    private static void AddMemoryMbRow(
        List<ReportSensorRow> dest,
        LocalizationManager loc,
        Dictionary<string, MetricStatistics> sensors,
        string sensorId)
    {
        if (!TryGetValid(sensors, sensorId, out MetricStatistics stat))
            return;

        static string FormatMb(double mb) => !double.IsFinite(mb) ? ""
            : mb >= 1024 ? string.Create(CultureInfo.InvariantCulture, $"{mb / 1024.0:F1} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{mb:F0} MB");

        dest.Add(new ReportSensorRow
        {
            SensorId = sensorId,
            DisplayName = SensorMetadataHelper.GetDisplayName(loc, sensorId),
            Unit = "MB",
            MinText = FormatMb(stat.Min),
            AvgText = FormatMb(stat.Avg),
            MaxText = FormatMb(stat.Max)
        });
    }
}
