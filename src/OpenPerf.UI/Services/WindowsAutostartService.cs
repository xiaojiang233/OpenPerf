using OpenPerf.Core.Windows;

namespace OpenPerf.UI.Services;

public static class WindowsAutostartService
{
    public static bool IsEnabled() => WindowsLogonTask.IsEnabled();

    public static bool SetEnabled(bool enabled) =>
        WindowsLogonTask.SetEnabled(enabled, enabled ? DaemonLauncherService.ResolveDaemonExecutablePath() : null);
}
