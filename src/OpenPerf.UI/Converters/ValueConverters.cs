using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using OpenPerf.Core.Models;

namespace OpenPerf.UI.Converters;

public static class MetricFormatter
{
    public static string FormatFloat(float value, string format, string suffix, string fallback) =>
        float.IsFinite(value)
            ? string.Create(CultureInfo.InvariantCulture, $"{value.ToString(format, CultureInfo.InvariantCulture)}{suffix}")
            : fallback;

    public static string FormatDouble(double value, string format, string suffix, string fallback) =>
        double.IsFinite(value)
            ? string.Create(CultureInfo.InvariantCulture, $"{value.ToString(format, CultureInfo.InvariantCulture)}{suffix}")
            : fallback;

    public static string FormatDuration(double seconds, string fallback)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            return fallback;

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{span.Minutes:D2}:{span.Seconds:D2}");
    }

    private const double BinaryGiB = 1_073_741_824.0;

    public static string FormatBytesAsGb(double bytes, string fallback) =>
        double.IsFinite(bytes) && bytes >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / BinaryGiB:F1} GB")
            : fallback;

    public static string FormatMemoryCapacityGb(double bytes, string fallback)
    {
        if (!double.IsFinite(bytes) || bytes <= 0)
            return fallback;

        double gib = bytes / BinaryGiB;
        double ceil = Math.Ceiling(gib);
        if (ceil >= 2 && (ceil - gib) <= 0.35)
            return string.Create(CultureInfo.InvariantCulture, $"{ceil:F0} GB");

        double rounded = Math.Round(gib);
        if (rounded >= 1 && Math.Abs(gib - rounded) <= 0.08)
            return string.Create(CultureInfo.InvariantCulture, $"{rounded:F0} GB");

        return string.Create(CultureInfo.InvariantCulture, $"{gib:F1} GB");
    }

    public static string FormatStorageCapacity(double bytes, string fallback)
    {
        if (!double.IsFinite(bytes) || bytes <= 0)
            return fallback;
        double tb = bytes / 1_000_000_000_000.0;
        if (tb >= 0.95)
            return string.Create(CultureInfo.InvariantCulture, $"{tb:F1} TB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_000_000_000.0:F0} GB");
    }

    public static string FormatThroughput(double bytesPerSec, string fallback)
    {
        if (!double.IsFinite(bytesPerSec) || bytesPerSec < 0)
            return fallback;
        if (bytesPerSec >= 1_000_000.0)
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1_000_000.0:F1} MB/s");
        return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1_000.0:F0} KB/s");
    }

    public static string FormatKwh(double kwh, string fallback) =>
        double.IsFinite(kwh)
            ? string.Create(CultureInfo.InvariantCulture, $"{kwh:F4} kWh")
            : fallback;

    public static string FormatCo2(double grams, double kg, string fallback)
    {
        if (!double.IsFinite(grams) && !double.IsFinite(kg))
            return fallback;
        if (double.IsFinite(kg) && kg >= 1.0)
            return string.Create(CultureInfo.InvariantCulture, $"{kg:F2} kg");
        return double.IsFinite(grams)
            ? string.Create(CultureInfo.InvariantCulture, $"{grams:F1} g")
            : fallback;
    }

    public static string? AppendUnit(double value, string unit, string format = "F1") =>
        double.IsFinite(value)
            ? string.IsNullOrEmpty(unit)
                ? value.ToString(format, CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{value.ToString(format, CultureInfo.InvariantCulture)} {unit}")
            : null;
}

public static class UiConverters
{
    private static readonly SolidColorBrush ConnectedBrush = new(Color.Parse("#10B981"));
    private static readonly SolidColorBrush DisconnectedBrush = new(Color.Parse("#EF4444"));
    private static readonly SolidColorBrush WarningBrush = new(Color.Parse("#F59E0B"));
    private static readonly SolidColorBrush MutedTextBrush = new(Color.Parse("#6C7282"));
    private static readonly Dictionary<string, SolidColorBrush> HexBrushCache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly IValueConverter StringNotEmpty =
        new FuncValueConverter<string?, bool>(value => !string.IsNullOrWhiteSpace(value));

    public static readonly IValueConverter StatusSeverityBackground =
        new FuncValueConverter<bool, IBrush>(isError =>
            isError ? new SolidColorBrush(Color.Parse("#1EEF4444")) : new SolidColorBrush(Color.Parse("#1E10B981")));

    public static readonly IValueConverter StatusSeverityBorder =
        new FuncValueConverter<bool, IBrush>(isError => isError ? DisconnectedBrush : ConnectedBrush);

    public static readonly IValueConverter PawnIoStatusBrush =
        new FuncValueConverter<PawnIoStatus, IBrush>(status => status switch
        {
            PawnIoStatus.Active => ConnectedBrush,
            PawnIoStatus.InstalledDisabled => WarningBrush,
            PawnIoStatus.NotInstalled => DisconnectedBrush,
            _ => MutedTextBrush
        });

    public static readonly IValueConverter HexToBrush =
        new FuncValueConverter<string?, IBrush>(hex =>
        {
            if (string.IsNullOrWhiteSpace(hex))
                return MutedTextBrush;
            if (!HexBrushCache.TryGetValue(hex, out SolidColorBrush? brush))
            {
                brush = Color.TryParse(hex, out Color parsed)
                    ? new SolidColorBrush(parsed)
                    : MutedTextBrush;
                HexBrushCache[hex] = brush;
            }
            return brush;
        });
}
