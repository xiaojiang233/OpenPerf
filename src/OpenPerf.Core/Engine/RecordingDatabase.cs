using Microsoft.Data.Sqlite;
using OpenPerf.Core.Models;

namespace OpenPerf.Core.Engine;

internal sealed class RecordingDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly SqliteCommand _frames;
    private readonly SqliteCommand _telemetry;
    private readonly SqliteCommand? _sensorSamples;

    public RecordingDatabase(string path, bool extended = false)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            _connection.Open();
            using var schema = _connection.CreateCommand();
            schema.CommandText = """
                PRAGMA user_version = 1;
                CREATE TABLE frames (
                    timestamp_us INTEGER NOT NULL, process_id INTEGER NOT NULL,
                    frame_time_ms REAL NOT NULL, source INTEGER NOT NULL);
                CREATE TABLE telemetry (
                    timestamp_us INTEGER NOT NULL, capabilities INTEGER NOT NULL,
                    cpu_package_watts REAL, gpu_watts REAL, battery_net_watts REAL,
                    battery_percent REAL, gpu_temperature_c REAL, gpu_clock_mhz REAL,
                    cpu_utilization_percent REAL, gpu_power_kind INTEGER NOT NULL);
                """;
            schema.ExecuteNonQuery();
            if (extended)
            {
                schema.CommandText = """
                    CREATE TABLE sensor_samples (
                        timestamp_ns INTEGER NOT NULL, sensor_id TEXT NOT NULL, value REAL NOT NULL);
                    CREATE INDEX sensor_samples_series ON sensor_samples(sensor_id, timestamp_ns);
                    """;
                schema.ExecuteNonQuery();
            }
            _transaction = _connection.BeginTransaction();
            _frames = Prepare("INSERT INTO frames VALUES ($time,$pid,$ms,$source)", "$time", "$pid", "$ms", "$source");
            _telemetry = Prepare(
                "INSERT INTO telemetry VALUES ($time,$caps,$cpu,$gpu,$battery,$percent,$temp,$clock,$util,$kind)",
                "$time", "$caps", "$cpu", "$gpu", "$battery", "$percent", "$temp", "$clock", "$util", "$kind");
            if (extended)
                _sensorSamples = Prepare("INSERT INTO sensor_samples VALUES ($time,$id,$value)", "$time", "$id", "$value");
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    private SqliteCommand Prepare(string sql, params string[] parameters)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        foreach (string parameter in parameters)
            command.Parameters.AddWithValue(parameter, DBNull.Value);
        command.Prepare();
        return command;
    }

    public void Append(long microseconds, FrameSample frame)
    {
        var p = _frames.Parameters;
        p[0].Value = microseconds;
        p[1].Value = (long)frame.ProcessId;
        p[2].Value = frame.FrameTimeMs;
        p[3].Value = (int)frame.Source;
        _frames.ExecuteNonQuery();
    }

    public void Append(long microseconds, SystemTelemetrySnapshot telemetry)
    {
        var p = _telemetry.Parameters;
        p[0].Value = microseconds;
        p[1].Value = (long)telemetry.Capabilities;
        p[2].Value = NullableValue(telemetry.CpuPackageWatts);
        p[3].Value = NullableValue(telemetry.GpuWatts);
        p[4].Value = NullableValue(telemetry.BatteryNetWatts);
        p[5].Value = NullableValue(telemetry.BatteryPercent);
        p[6].Value = NullableValue(telemetry.GpuTemperatureC);
        p[7].Value = NullableValue(telemetry.GpuClockMhz);
        p[8].Value = NullableValue(telemetry.CpuUtilizationPercent);
        p[9].Value = (int)telemetry.GpuPowerKind;
        _telemetry.ExecuteNonQuery();
    }

    private static object NullableValue(float value) => float.IsFinite(value) ? value : DBNull.Value;

    public void AppendSensor(long nanoseconds, string sensorId, double value)
    {
        if (_sensorSamples is null) return;
        var p = _sensorSamples.Parameters;
        p[0].Value = nanoseconds;
        p[1].Value = sensorId;
        p[2].Value = value;
        _sensorSamples.ExecuteNonQuery();
    }

    public void Commit() => _transaction.Commit();

    public void Dispose()
    {
        _frames.Dispose();
        _telemetry.Dispose();
        _sensorSamples?.Dispose();
        _transaction.Dispose();
        _connection.Dispose();
    }
}
