namespace OpenPerf.Core.Models;

public enum PowerSourceMode { Unavailable, MeasuredBattery, EstimatedWall, ComponentOnly }

public readonly record struct SystemPowerReadingEstimate(
    double InputWatts, double EstimatedWallPowerWatts, PowerSourceMode PowerSourceMode)
{
    public static SystemPowerReadingEstimate Unavailable => new(double.NaN, double.NaN, PowerSourceMode.Unavailable);
}

public readonly record struct SystemConsumption(
    double ConsumedEnergyJoules, double ConsumedEnergyMWh, double ConsumedEnergyKwh,
    double EstimatedCo2Grams, double EstimatedCo2Kg, double EstimatedElectricityCost,
    double CoverageSeconds, PowerSourceMode PowerSourceMode,
    double MeasuredBatteryKwh, double EstimatedWallKwh, double ComponentOnlyKwh)
{
    public static SystemConsumption Unavailable => new(double.NaN, double.NaN, double.NaN, double.NaN,
        double.NaN, double.NaN, 0, PowerSourceMode.Unavailable, 0, 0, 0);
}
