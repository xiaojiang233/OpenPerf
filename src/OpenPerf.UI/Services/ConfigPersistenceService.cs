using System.Text.Encodings.Web;
using System.Text.Json;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Models;

namespace OpenPerf.UI.Services;

/// <summary>Loads and persists Daemon startup configuration in the OpenPerf state directory.</summary>
public sealed class ConfigPersistenceService
{
    private static readonly OpenPerfJsonContext IndentedJsonContext = new(new JsonSerializerOptions(OpenPerfJsonContext.Default.Options)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public string ConfigFilePath => Path.Combine(IpcEndpoint.StateDirectory, "config.json");

    public string GetEffectiveRecordingDirectory(MonitorConfig? config) =>
        !string.IsNullOrWhiteSpace(config?.RecordingDirectory)
            ? config.RecordingDirectory
            : Path.Combine(IpcEndpoint.StateDirectory, "recordings");

    public MonitorConfig LoadLocalOrDefault()
    {
        try
        {
            if (!File.Exists(ConfigFilePath))
                return new MonitorConfig();

            MonitorConfig? loaded = JsonSerializer.Deserialize(File.ReadAllBytes(ConfigFilePath), OpenPerfJsonContext.Default.MonitorConfig);
            if (loaded is null)
                return new MonitorConfig();

            loaded.Validate();
            return loaded with { ProcessFilter = loaded.ProcessFilter?.UpgradeLegacyDefaults() };
        }
        catch
        {
            return new MonitorConfig();
        }
    }

    public void Save(MonitorConfig config)
    {
        config.Validate();

        string stateDir = IpcEndpoint.StateDirectory;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(stateDir);
        }
        else
        {
            const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(stateDir, UserOnly);
        }

        string tempPath = ConfigFilePath + ".tmp";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(config, IndentedJsonContext.MonitorConfig);
        File.WriteAllBytes(tempPath, json);
        File.Move(tempPath, ConfigFilePath, overwrite: true);
    }
}
