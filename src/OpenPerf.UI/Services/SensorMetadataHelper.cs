using System.Globalization;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.Models;

/// <summary>Maps canonical OpenPerf sensor IDs to localized display names, units, scaled timeline values, and plot colors.</summary>
public static class SensorMetadataHelper
{
    private static readonly string[] PaletteHex =
    [
        "#F59E0B", "#A78BFA", "#10B981", "#22D3EE", "#FB7185",
        "#60A5FA", "#34D399", "#FBBF24", "#F472B6", "#818CF8",
        "#38BDF8", "#FB923C"
    ];

    public static string GetDisplayName(LocalizationManager loc, string sensorId)
    {
        if (string.IsNullOrWhiteSpace(sensorId))
            return string.Empty;

        // Per-logical-core pattern: cpu.core.<index>.load_percent
        if (sensorId.StartsWith("cpu.core.", StringComparison.Ordinal) &&
            sensorId.EndsWith(".load_percent", StringComparison.Ordinal))
        {
            string idxStr = sensorId["cpu.core.".Length..^".load_percent".Length];
            if (int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int coreIdx))
                return loc.Format("sensor.cpu.core_load_percent", coreIdx);
        }

        // GPU slot pattern: gpu.<slot>.<metric>
        if (sensorId.StartsWith("gpu.", StringComparison.Ordinal))
        {
            int secondDot = sensorId.IndexOf('.', 4);
            if (secondDot > 4 && int.TryParse(sensorId.AsSpan(4, secondDot - 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int gpuSlot))
            {
                string key = "sensor.gpu." + sensorId[(secondDot + 1)..];
                string translated = loc.T(key);
                string metricName = translated != key ? translated : sensorId[(secondDot + 1)..];
                return $"[GPU {gpuSlot}] {metricName}";
            }
        }

        // Motherboard fan pattern: motherboard.fan.<channel>.<metric>
        if (sensorId.StartsWith("motherboard.fan.", StringComparison.Ordinal))
        {
            int secondDot = sensorId.IndexOf('.', "motherboard.fan.".Length);
            if (secondDot > 0 && int.TryParse(sensorId.AsSpan("motherboard.fan.".Length, secondDot - "motherboard.fan.".Length),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out int fanCh))
            {
                string metric = sensorId[(secondDot + 1)..];
                string key = "sensor.motherboard.fan." + metric;
                string translated = loc.T(key);
                string metricName = translated != key ? translated : metric;
                return $"#{fanCh} {metricName}";
            }
        }

        string directKey = "sensor." + sensorId;
        string label = loc.T(directKey);
        return label != directKey ? label : sensorId;
    }

    public static string InferUnit(string sensorId)
    {
        if (sensorId.EndsWith("_percent", StringComparison.Ordinal)) return "%";
        if (sensorId.EndsWith("_c", StringComparison.Ordinal)) return "°C";
        if (sensorId.EndsWith("_mhz", StringComparison.Ordinal)) return "MHz";
        if (sensorId.EndsWith("_watts", StringComparison.Ordinal)) return "W";
        if (sensorId.EndsWith("_joules", StringComparison.Ordinal)) return "J";
        if (sensorId.EndsWith("_rpm", StringComparison.Ordinal)) return "RPM";
        if (sensorId.EndsWith("_gb", StringComparison.Ordinal)) return "GB";
        if (sensorId.EndsWith("_mb", StringComparison.Ordinal)) return "MB";
        if (sensorId.EndsWith("_mb_per_second", StringComparison.Ordinal)) return "MB/s";
        if (sensorId.EndsWith("_kb_per_second", StringComparison.Ordinal)) return "KB/s";
        if (sensorId.EndsWith("_bytes_per_second", StringComparison.Ordinal)) return "B/s";
        if (sensorId.EndsWith("_bytes", StringComparison.Ordinal)) return "B";
        return string.Empty;
    }

    public static (string NormalizedId, string Unit, double Scale) NormalizeRawSeries(string rawSensorId) => rawSensorId switch
    {
        "memory.physical_used_bytes" => ("memory.physical_used_gb", "GB", 1e-9),
        "memory.physical_total_bytes" => ("memory.physical_total_bytes", "GB", 1e-9),
        "memory.commit_used_bytes" => ("memory.commit_used_bytes", "GB", 1e-9),
        "memory.commit_limit_bytes" => ("memory.commit_limit_bytes", "GB", 1e-9),
        "memory.game_working_set_bytes" => ("memory.game_working_set_mb", "MB", 1e-6),
        "disk.read_bytes_per_second" => ("disk.read_mb_per_second", "MB/s", 1e-6),
        "disk.write_bytes_per_second" => ("disk.write_mb_per_second", "MB/s", 1e-6),
        "network.receive_bytes_per_second" => ("network.receive_kb_per_second", "KB/s", 1e-3),
        "network.send_bytes_per_second" => ("network.send_kb_per_second", "KB/s", 1e-3),
        _ when rawSensorId.StartsWith("gpu.", StringComparison.Ordinal) && rawSensorId.EndsWith(".memory_used_bytes", StringComparison.Ordinal)
            => (rawSensorId[..^"bytes".Length] + "mb", "MB", 1e-6),
        _ when rawSensorId.StartsWith("gpu.", StringComparison.Ordinal) && rawSensorId.EndsWith(".memory_total_bytes", StringComparison.Ordinal)
            => (rawSensorId, "GB", 1e-9),
        _ => (rawSensorId, InferUnit(rawSensorId), 1.0)
    };

    public static bool IsMetadataOnlySeries(string sensorId) =>
        sensorId.EndsWith(".vendor", StringComparison.Ordinal) ||
        sensorId.EndsWith(".power_kind", StringComparison.Ordinal) ||
        sensorId.EndsWith(".luid_low", StringComparison.Ordinal) ||
        sensorId.EndsWith(".luid_high", StringComparison.Ordinal) ||
        sensorId.EndsWith(".temperature_source", StringComparison.Ordinal) ||
        sensorId.EndsWith(".role", StringComparison.Ordinal) ||
        sensorId.EndsWith(".power_source_mode", StringComparison.Ordinal);

    public static string GetSeriesColorHex(string sensorId) => sensorId switch
    {
        "system.input_watts" => "#F59E0B",
        "system.estimated_wall_watts" => "#FB7185",
        "cpu.package_watts" => "#A78BFA",
        "cpu.load_percent" => "#38BDF8",
        "cpu.effective_mhz" => "#60A5FA",
        "cpu.temperature_c" => "#FB923C",
        "gpu.0.tbp_watts" or "gpu.0.watts" => "#FBBF24",
        "gpu.0.load_percent" => "#10B981",
        "gpu.0.core_mhz" => "#22D3EE",
        "gpu.0.temperature_c" => "#F472B6",
        "gpu.0.hotspot_c" => "#EF4444",
        "gpu.0.memory_used_mb" => "#818CF8",
        "memory.physical_used_gb" or "memory.physical_used_percent" => "#A78BFA",
        "disk.nvme_temperature_c" => "#FBBF24",
        "battery.net_watts" => "#10B981",
        _ => PickDeterministicColor(sensorId)
    };

    private static string PickDeterministicColor(string key)
    {
        uint hash = 2166136261u;
        foreach (char c in key)
            hash = (hash ^ c) * 16777619u;
        return PaletteHex[(int)(hash % (uint)PaletteHex.Length)];
    }
}
