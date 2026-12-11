using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;

#if OPENPERF_WINDOWS
using System.Runtime.Versioning;
using OpenPerf.Platform.Windows;
[assembly: SupportedOSPlatform("windows")]
#elif OPENPERF_LINUX
using OpenPerf.Platform.Linux;
#elif OPENPERF_MACOS
using OpenPerf.Platform.MacOS;
#endif

namespace OpenPerf.Daemon;

internal static class PlatformServices
{
    public static IFrameCollector CreateFrames(MonitorConfig config)
    {
        if (config.ForceSimulatedFrames)
            return new SimulatedFrameCollector();

#if OPENPERF_WINDOWS
        return new PresentMonFrameCollector(config);
#else
        return CreateStub();
#endif
    }

    public static IGpuSensorProvider CreateGpu()
    {
#if OPENPERF_WINDOWS
        return new WindowsGpuProvider();
#elif OPENPERF_LINUX
        return new OpenPerf.Platform.Gpu.NvmlGpuProvider();
#else
        return CreateStub();
#endif
    }

    public static ISystemPowerProvider CreatePower(MonitorConfig config)
    {
#if OPENPERF_WINDOWS
        return new WindowsPowerProvider(config.CpuPackagePowerCounterPath);
#else
        return CreateStub();
#endif
    }

    public static ISystemHardwareProvider? CreateSystemHardware()
    {
#if OPENPERF_WINDOWS
        return new WindowsSystemHardwareProvider();
#else
        return null;
#endif
    }

    public static PawnIoStatus GetPawnIoStatus(MonitorConfig config)
    {
#if OPENPERF_WINDOWS
        return WindowsSystemHardwareProvider.ProbePawnIoStatus(config);
#else
        return PawnIoStatus.UnsupportedPlatform;
#endif
    }

    public static SystemHardwareSpecs? CollectHardwareSpecs()
    {
#if OPENPERF_WINDOWS
        return WindowsSystemHardwareProvider.CollectHardwareSpecsStatic();
#else
        return null;
#endif
    }

#if OPENPERF_LINUX
    private static LinuxPlatformStub CreateStub() => new();
#elif OPENPERF_MACOS
    private static MacOSPlatformStub CreateStub() => new();
#elif !OPENPERF_WINDOWS
#error OpenPerf.Daemon requires a Windows, Linux or macOS runtime identifier.
#endif
}
