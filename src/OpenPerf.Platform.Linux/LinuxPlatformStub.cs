using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;

namespace OpenPerf.Platform.Linux;

public sealed class LinuxPlatformStub : IFrameCollector, IGpuSensorProvider, ISystemPowerProvider, IOverlayRenderer
{
    // Future frame source: MangoHud or an opt-in Vulkan layer feed.
    // Keep in-process layers outside the default, injection-free collector.
    public FrameSource Source => FrameSource.Unavailable;
    public int Collect(Span<FrameSample> destination) => 0;

    // Linux NVML is a separate provider. Future system providers can read /sys/class/hwmon,
    // /sys/class/powercap/intel-rapl, /proc/meminfo, /proc/net/dev and /sys/class/power_supply.
    // Map /sys/class/hwmon/hwmon*/fan*_input (RPM), fan*_label and pwm* to eight fan slots.
    public GpuVendor Vendor => GpuVendor.Unknown;
    public GpuReading Read(bool includePower) => GpuReading.Unavailable;
    public SystemPowerReading Read() => SystemPowerReading.Unavailable;

    // Future overlay: Wayland Layer-Shell when the compositor supports it.
    public bool IsAvailable => false;
    public OverlayCommands PumpEvents() => OverlayCommands.None;
    public void SetVisible(bool visible) { }
    public void Render(in LiveMetrics metrics, ReadOnlySpan<float> frameTimesMs) { }
    public void Dispose() { }
}
