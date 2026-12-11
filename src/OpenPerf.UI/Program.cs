using Avalonia;
using OpenPerf.UI.Services;

namespace OpenPerf.UI;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        bool isReportMode = HasReportFlag(args);
        using Mutex? singleInstance = isReportMode
            ? null
            : DaemonLauncherService.AcquireSingleInstanceOrActivateExisting(args);

        if (!isReportMode && singleInstance is null)
            return;

        if (!isReportMode)
            DaemonLauncherService.EnsureDaemonRunning();

        AppBuilder.Configure<App>()
#if OPENPERF_WIN32_UI
            .UseHarfBuzz()
            .UseWin32()
            .UseSkia()
#else
            .UsePlatformDetect()
#endif
            .WithInterFont()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }

    private static bool HasReportFlag(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.Equals("--report", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--report=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
