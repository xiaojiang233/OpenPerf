using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Models;
using OpenPerf.UI.Converters;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

/// <summary>LuDaShi-style hardware overview landing page: Computer Configuration + 4 Clean Real-Time Status Cards.</summary>
public sealed partial class HardwareOverviewViewModel : ViewModelBase
{
    private readonly DaemonClientService _daemon;
    private SystemHardwareSpecs? _lastSpecs;
    private CancellationTokenSource? _copiedBannerCts;

    public HardwareOverviewViewModel(
        LocalizationManager localization,
        DaemonClientService daemon,
        PawnIoCoordinator pawnIo)
        : base(localization)
    {
        _daemon = daemon;
        PawnIo = pawnIo;
        _daemon.StateUpdated += OnDaemonStateUpdated;
        Refresh();
    }

    public PawnIoCoordinator PawnIo { get; }
    public event Action<string>? CopySpecsToClipboardRequested;

    public ObservableCollection<HardwareSpecRow> SpecRows { get; } = new();
    public ObservableCollection<TelemetryMetricLine> SystemMetrics { get; } = new();
    public ObservableCollection<TelemetryMetricLine> CpuMetrics { get; } = new();
    public ObservableCollection<LiveGpuCardItem> GpuCards { get; } = new();
    public ObservableCollection<TelemetryMetricLine> StorageFanMetrics { get; } = new();
    public ObservableCollection<LiveFanItem> FanItems { get; } = new();

    [ObservableProperty] private bool _hasSpecs;
    [ObservableProperty] private bool _copiedRecently;

    // 0. System Power & Network Overview
    [ObservableProperty] private bool _hasSystemOverview;
    [ObservableProperty] private bool _hasSystemPower;
    [ObservableProperty] private string _systemPowerText = string.Empty;
    [ObservableProperty] private string _systemPowerModeLabel = string.Empty;
    [ObservableProperty] private bool _showGpuPowerHint;

    // 1. CPU Card
    [ObservableProperty] private string _cpuModelName = string.Empty;
    [ObservableProperty] private bool _hasCpuUsage;
    [ObservableProperty] private double _cpuUsagePercent;
    [ObservableProperty] private string _cpuUsageText = string.Empty;
    [ObservableProperty] private bool _hasCpuCardData;

    // 2. GPU Card
    [ObservableProperty] private bool _hasGpuData;

    // 3. Memory & Virtual Memory Card
    [ObservableProperty] private bool _hasMemoryData;
    [ObservableProperty] private double _ramUsagePercent;
    [ObservableProperty] private string _ramUsagePercentText = string.Empty;
    [ObservableProperty] private string _ramUsedTotalText = string.Empty;
    [ObservableProperty] private bool _hasRamAvailable;
    [ObservableProperty] private string _ramAvailableText = string.Empty;
    [ObservableProperty] private bool _hasGameWorkingSet;
    [ObservableProperty] private string _gameWorkingSetText = string.Empty;
    [ObservableProperty] private bool _hasCommitMemory;
    [ObservableProperty] private double _commitUsagePercent;
    [ObservableProperty] private string _commitUsagePercentText = string.Empty;
    [ObservableProperty] private string _commitUsedTotalText = string.Empty;

    // 4. Storage & Cooling Card
    [ObservableProperty] private bool _hasStorageOrFanData;

    [RelayCommand]
    private void CopySpecs()
    {
        if (SpecRows.Count == 0)
            return;

        var sb = new StringBuilder();
        foreach (HardwareSpecRow row in SpecRows)
            sb.Append(row.Label).Append(": ").AppendLine(row.Value);

        CopySpecsToClipboardRequested?.Invoke(sb.ToString().TrimEnd());

        _copiedBannerCts?.Cancel();
        _copiedBannerCts?.Dispose();
        _copiedBannerCts = new CancellationTokenSource();
        CopiedRecently = true;
        _ = HideCopiedAfterDelayAsync(_copiedBannerCts.Token);
    }

    private async Task HideCopiedAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(2000, ct);
            CopiedRecently = false;
        }
        catch (OperationCanceledException) { }
    }

    private void OnDaemonStateUpdated() => Refresh();

    private void Refresh()
    {
        if (_daemon.LatestHardwareSpecs is { } specs)
        {
            if (!ReferenceEquals(specs, _lastSpecs))
            {
                _lastSpecs = specs;
                RebuildSpecRows(specs);
            }
            CpuModelName = specs.CpuName;
        }

        DaemonStatus? status = _daemon.LatestStatus;
        if (status is null)
        {
            HasSystemOverview = false;
            HasSystemPower = false;
            ShowGpuPowerHint = false;
            SystemMetrics.Clear();
            CpuMetrics.Clear();
            GpuCards.Clear();
            StorageFanMetrics.Clear();
            FanItems.Clear();
            HasCpuUsage = false;
            HasCpuCardData = false;
            HasGpuData = false;
            HasMemoryData = false;
            HasRamAvailable = false;
            HasGameWorkingSet = false;
            HasCommitMemory = false;
            HasStorageOrFanData = false;
            return;
        }

        HardwareStatus? hw = status.Hardware;
        SystemTelemetrySnapshot legacy = status.Live.Telemetry;

        // 0. System Power & Network Strip
        SystemMetrics.Clear();
        SystemPowerReadingEstimate sysPower = status.Live.SystemPower ?? SystemPowerReadingEstimate.Unavailable;
        double primaryWatts = sysPower.PowerSourceMode == PowerSourceMode.EstimatedWall && double.IsFinite(sysPower.EstimatedWallPowerWatts)
            ? sysPower.EstimatedWallPowerWatts
            : sysPower.InputWatts;
        HasSystemPower = double.IsFinite(primaryWatts) && sysPower.PowerSourceMode != PowerSourceMode.Unavailable;
        if (HasSystemPower)
        {
            SystemPowerText = string.Create(CultureInfo.InvariantCulture, $"{primaryWatts:F1} W");
            SystemPowerModeLabel = sysPower.PowerSourceMode switch
            {
                PowerSourceMode.EstimatedWall => Loc.T("ui.hardware.power_mode_wall"),
                PowerSourceMode.MeasuredBattery => Loc.T("ui.hardware.power_mode_battery"),
                _ => Loc.T("ui.hardware.power_mode_component")
            };
        }
        else
        {
            SystemPowerText = string.Empty;
            SystemPowerModeLabel = string.Empty;
        }

        float legacyCpuPower = hw is not null && float.IsFinite(hw.CpuPackageWatts) ? hw.CpuPackageWatts : legacy.CpuPackageWatts;
        double componentSum = float.IsFinite(legacyCpuPower) ? legacyCpuPower : 0;
        bool hasComponentCpu = float.IsFinite(legacyCpuPower);
        bool hasComponentGpu = false;
        bool hasMissingDiscreteGpuPower = false;
        if (hw is { Gpus.Length: > 0 })
        {
            foreach (GpuTelemetry g in hw.Gpus)
            {
                if (float.IsFinite(g.PowerWatts))
                {
                    if (!g.IsIntegrated || !hasComponentCpu)
                    {
                        componentSum += g.PowerWatts;
                        hasComponentGpu = true;
                    }
                }
                else if (!g.IsIntegrated)
                {
                    hasMissingDiscreteGpuPower = true;
                }
            }
        }
        else if (float.IsFinite(legacy.GpuWatts))
        {
            componentSum += legacy.GpuWatts;
            hasComponentGpu = true;
        }

        if (hasComponentCpu && hasComponentGpu)
        {
            SystemMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.hardware.power_component_sum"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{componentSum:F1} W")
            });
        }

        if (hw is not null)
        {
            if (float.IsFinite(hw.BatteryPercent))
            {
                string supply = hw.BatterySupply == BatterySupply.Ac
                    ? Loc.T("ui.hardware.battery_ac")
                    : Loc.Format("ui.hardware.battery_dc", hw.BatteryPercent);
                SystemMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("sensor.battery.percent"),
                    Value = hw.BatterySupply == BatterySupply.Ac ? $"{hw.BatteryPercent:F0}% · {supply}" : supply
                });
            }
            else if (hw.BatterySupply == BatterySupply.Ac)
            {
                SystemMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.supply_mode"),
                    Value = Loc.T("ui.hardware.battery_ac")
                });
            }

            if (double.IsFinite(hw.NetworkReceiveBytesPerSecond))
            {
                SystemMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.net_rx"),
                    Value = MetricFormatter.FormatThroughput(hw.NetworkReceiveBytesPerSecond, "")
                });
            }
            if (double.IsFinite(hw.NetworkSendBytesPerSecond))
            {
                SystemMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.net_tx"),
                    Value = MetricFormatter.FormatThroughput(hw.NetworkSendBytesPerSecond, "")
                });
            }
        }

        ShowGpuPowerHint = _daemon.LatestConfig?.EnableGpuPowerPolling != true
            && sysPower.PowerSourceMode == PowerSourceMode.ComponentOnly
            && hasMissingDiscreteGpuPower;
        HasSystemOverview = HasSystemPower || SystemMetrics.Count > 0;

        // 1. CPU Card (utilization / peak core / temperature / power / frequency / base clock)
        float cpuLoad = hw is not null && float.IsFinite(hw.CpuLoadPercent) ? hw.CpuLoadPercent : legacy.CpuUtilizationPercent;
        HasCpuUsage = float.IsFinite(cpuLoad);
        if (HasCpuUsage)
        {
            CpuUsagePercent = Math.Clamp(cpuLoad, 0, 100);
            CpuUsageText = string.Create(CultureInfo.InvariantCulture, $"{cpuLoad:F0}%");
        }
        else
        {
            CpuUsagePercent = 0;
            CpuUsageText = string.Empty;
        }

        CpuMetrics.Clear();
        if (hw is not null && float.IsFinite(hw.CpuMaxCoreLoadPercent))
        {
            CpuMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.hardware.cpu_peak_core"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{hw.CpuMaxCoreLoadPercent:F0}%")
            });
        }
        if (hw is not null && float.IsFinite(hw.CpuTemperatureC))
        {
            CpuMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.hardware.temp"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{hw.CpuTemperatureC:F1} °C")
            });
        }
        float cpuWatts = hw is not null && float.IsFinite(hw.CpuPackageWatts) ? hw.CpuPackageWatts : legacy.CpuPackageWatts;
        if (float.IsFinite(cpuWatts))
        {
            CpuMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.hardware.power"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{cpuWatts:F1} W")
            });
        }
        if (hw is not null && float.IsFinite(hw.CpuEffectiveMhz))
        {
            CpuMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.hardware.clock"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{hw.CpuEffectiveMhz:F0} MHz")
            });
        }
        if (_lastSpecs is { CpuNominalMhz: > 0 })
        {
            CpuMetrics.Add(new TelemetryMetricLine
            {
                Label = Loc.T("ui.hardware.cpu_base_clock"),
                Value = string.Create(CultureInfo.InvariantCulture, $"{_lastSpecs.CpuNominalMhz:F0} MHz")
            });
        }
        HasCpuCardData = HasCpuUsage || CpuMetrics.Count > 0;

        // 2. GPU Card (utilization / core & hotspot temp / core & VRAM clock / VRAM / power / fan)
        GpuCards.Clear();
        if (hw is { Gpus.Length: > 0 })
        {
            string missingPower = Loc.T(_daemon.LatestConfig?.EnableGpuPowerPolling == false
                ? "ui.hardware.gpu_power_polling_off"
                : "ui.hardware.gpu_power_no_reading");
            for (int i = 0; i < hw.Gpus.Length; i++)
            {
                GpuTelemetry gpu = hw.Gpus[i];
                bool hasPower = float.IsFinite(gpu.PowerWatts) && gpu.PowerWatts >= 0;
                var metrics = new List<TelemetryMetricLine>(8);
                if (float.IsFinite(gpu.LoadPercent))
                    metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.usage"), Value = string.Create(CultureInfo.InvariantCulture, $"{gpu.LoadPercent:F0}%") });
                if (float.IsFinite(gpu.CoreTemperatureC))
                    metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.temp"), Value = string.Create(CultureInfo.InvariantCulture, $"{gpu.CoreTemperatureC:F1} °C") });
                if (float.IsFinite(gpu.HotspotTemperatureC))
                    metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.hotspot"), Value = string.Create(CultureInfo.InvariantCulture, $"{gpu.HotspotTemperatureC:F1} °C") });
                if (float.IsFinite(gpu.CoreClockMhz))
                    metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.clock"), Value = string.Create(CultureInfo.InvariantCulture, $"{gpu.CoreClockMhz:F0} MHz") });
                if (float.IsFinite(gpu.MemoryClockMhz))
                    metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.gpu_mem_clock"), Value = string.Create(CultureInfo.InvariantCulture, $"{gpu.MemoryClockMhz:F0} MHz") });
                if (double.IsFinite(gpu.MemoryUsedBytes) || double.IsFinite(gpu.MemoryTotalBytes))
                {
                    string vramText = double.IsFinite(gpu.MemoryUsedBytes) && double.IsFinite(gpu.MemoryTotalBytes)
                        ? $"{MetricFormatter.FormatBytesAsGb(gpu.MemoryUsedBytes, "")} / {MetricFormatter.FormatMemoryCapacityGb(gpu.MemoryTotalBytes, "")}"
                        : double.IsFinite(gpu.MemoryUsedBytes)
                            ? MetricFormatter.FormatBytesAsGb(gpu.MemoryUsedBytes, "")
                            : MetricFormatter.FormatMemoryCapacityGb(gpu.MemoryTotalBytes, "");
                    if (!string.IsNullOrWhiteSpace(vramText))
                        metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.vram"), Value = vramText });
                }
                if (float.IsFinite(gpu.FanRpm) || float.IsFinite(gpu.FanPercent))
                {
                    string fan = float.IsFinite(gpu.FanRpm) && float.IsFinite(gpu.FanPercent)
                        ? string.Create(CultureInfo.InvariantCulture, $"{gpu.FanRpm:F0} RPM ({gpu.FanPercent:F0}%)")
                        : float.IsFinite(gpu.FanRpm)
                            ? string.Create(CultureInfo.InvariantCulture, $"{gpu.FanRpm:F0} RPM")
                            : string.Create(CultureInfo.InvariantCulture, $"{gpu.FanPercent:F0}%");
                    metrics.Add(new TelemetryMetricLine { Label = Loc.T("ui.hardware.fan"), Value = fan });
                }

                if (metrics.Count == 0 && !hasPower)
                    continue;

                metrics.Insert(0, new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.power"),
                    Value = hasPower ? string.Create(CultureInfo.InvariantCulture, $"{gpu.PowerWatts:F1} W") : missingPower
                });

                string gpuName = _lastSpecs is not null && i < _lastSpecs.Gpus.Length
                    ? _lastSpecs.Gpus[i].Name
                    : gpu.Vendor.ToString();

                bool hasGpuLoad = float.IsFinite(gpu.LoadPercent);
                GpuCards.Add(new LiveGpuCardItem
                {
                    Name = gpuName,
                    PrimaryBadge = Loc.T("ui.hardware.primary_badge"),
                    IsPrimary = i == hw.PrimaryGpuIndex,
                    HasLoadPercent = hasGpuLoad,
                    LoadPercent = hasGpuLoad ? Math.Clamp(gpu.LoadPercent, 0, 100) : 0,
                    LoadPercentText = hasGpuLoad ? string.Create(CultureInfo.InvariantCulture, $"{gpu.LoadPercent:F0}%") : string.Empty,
                    Metrics = metrics
                });
            }
        }
        HasGpuData = GpuCards.Count > 0;

        // 3. Memory & Virtual Memory (Commit Charge) Card
        if (hw is not null && double.IsFinite(hw.RamUsedBytes) && double.IsFinite(hw.RamTotalBytes) && hw.RamTotalBytes > 0)
        {
            HasMemoryData = true;
            double pct = float.IsFinite(hw.RamUsedPercent)
                ? hw.RamUsedPercent
                : hw.RamUsedBytes / hw.RamTotalBytes * 100.0;
            RamUsagePercent = Math.Clamp(pct, 0, 100);
            RamUsagePercentText = string.Create(CultureInfo.InvariantCulture, $"{pct:F0}%");
            RamUsedTotalText = $"{MetricFormatter.FormatBytesAsGb(hw.RamUsedBytes, "")} / {MetricFormatter.FormatBytesAsGb(hw.RamTotalBytes, "")}";
            double availBytes = Math.Max(0, hw.RamTotalBytes - hw.RamUsedBytes);
            HasRamAvailable = double.IsFinite(availBytes);
            RamAvailableText = HasRamAvailable ? MetricFormatter.FormatBytesAsGb(availBytes, "") : string.Empty;
            HasGameWorkingSet = double.IsFinite(hw.GameWorkingSetBytes) && hw.GameWorkingSetBytes > 0;
            GameWorkingSetText = HasGameWorkingSet ? MetricFormatter.FormatBytesAsGb(hw.GameWorkingSetBytes, "") : string.Empty;

            if (double.IsFinite(hw.CommitUsedBytes) && double.IsFinite(hw.CommitLimitBytes) && hw.CommitLimitBytes > 0)
            {
                double commitPct = hw.CommitUsedBytes / hw.CommitLimitBytes * 100.0;
                HasCommitMemory = true;
                CommitUsagePercent = Math.Clamp(commitPct, 0, 100);
                CommitUsagePercentText = string.Create(CultureInfo.InvariantCulture, $"{commitPct:F0}%");
                CommitUsedTotalText = $"{MetricFormatter.FormatBytesAsGb(hw.CommitUsedBytes, "")} / {MetricFormatter.FormatBytesAsGb(hw.CommitLimitBytes, "")}";
            }
            else
            {
                HasCommitMemory = false;
            }
        }
        else
        {
            HasMemoryData = false;
            HasRamAvailable = false;
            HasGameWorkingSet = false;
            HasCommitMemory = false;
        }

        // 4. Storage & Cooling Card
        StorageFanMetrics.Clear();
        FanItems.Clear();
        if (hw is not null)
        {
            if (float.IsFinite(hw.NvmeTemperatureC))
            {
                StorageFanMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.nvme_temp"),
                    Value = string.Create(CultureInfo.InvariantCulture, $"{hw.NvmeTemperatureC:F0} °C")
                });
            }
            if (double.IsFinite(hw.DiskReadBytesPerSecond))
            {
                StorageFanMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.disk_read"),
                    Value = MetricFormatter.FormatThroughput(hw.DiskReadBytesPerSecond, "")
                });
            }
            if (double.IsFinite(hw.DiskWriteBytesPerSecond))
            {
                StorageFanMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.disk_write"),
                    Value = MetricFormatter.FormatThroughput(hw.DiskWriteBytesPerSecond, "")
                });
            }
            if (float.IsFinite(hw.DiskActivePercent))
            {
                StorageFanMetrics.Add(new TelemetryMetricLine
                {
                    Label = Loc.T("ui.hardware.disk_active"),
                    Value = string.Create(CultureInfo.InvariantCulture, $"{hw.DiskActivePercent:F0}%")
                });
            }

            foreach (FanChannelTelemetry fan in hw.MotherboardFans)
            {
                if (!float.IsFinite(fan.Rpm) && !float.IsFinite(fan.PwmPercent))
                    continue;
                string roleName = fan.Role switch
                {
                    FanChannelRole.Cpu => Loc.T("sensor.motherboard.fan.cpu"),
                    FanChannelRole.Pump => Loc.T("sensor.motherboard.fan.pump"),
                    FanChannelRole.System => Loc.T("sensor.motherboard.fan.system"),
                    _ => Loc.T("sensor.motherboard.fan.unknown")
                };
                string rpm = float.IsFinite(fan.Rpm) && float.IsFinite(fan.PwmPercent)
                    ? string.Create(CultureInfo.InvariantCulture, $"{fan.Rpm:F0} RPM ({fan.PwmPercent:F0}%)")
                    : float.IsFinite(fan.Rpm)
                        ? string.Create(CultureInfo.InvariantCulture, $"{fan.Rpm:F0} RPM")
                        : string.Create(CultureInfo.InvariantCulture, $"{fan.PwmPercent:F0}%");
                FanItems.Add(new LiveFanItem { Label = $"{roleName} #{fan.ChannelId}", RpmText = rpm });
            }
        }
        HasStorageOrFanData = StorageFanMetrics.Count > 0 || FanItems.Count > 0;
    }

    private void RebuildSpecRows(SystemHardwareSpecs specs)
    {
        SpecRows.Clear();

        if (!string.IsNullOrWhiteSpace(specs.CpuName))
        {
            string cpuDesc = specs.CpuPhysicalCores > 0
                ? $"{specs.CpuName} ({Loc.Format("ui.hardware.cores_threads", specs.CpuPhysicalCores, specs.CpuLogicalThreads)})"
                : specs.CpuName;
            SpecRows.Add(new HardwareSpecRow { Label = Loc.T("ui.hardware.spec_cpu"), Value = cpuDesc });
        }

        if (specs.Gpus.Length > 0)
        {
            var gpuStrings = new List<string>(specs.Gpus.Length);
            foreach (GpuSpec g in specs.Gpus)
            {
                string vram = double.IsFinite(g.VramBytes) && g.VramBytes > 0
                    ? $" ({MetricFormatter.FormatMemoryCapacityGb(g.VramBytes, "")})"
                    : string.Empty;
                gpuStrings.Add(g.Name + vram);
            }
            SpecRows.Add(new HardwareSpecRow { Label = Loc.T("ui.hardware.spec_gpu"), Value = string.Join("  ·  ", gpuStrings) });
        }

        if (double.IsFinite(specs.TotalRamBytes) && specs.TotalRamBytes > 0)
        {
            SpecRows.Add(new HardwareSpecRow
            {
                Label = Loc.T("ui.hardware.spec_ram"),
                Value = MetricFormatter.FormatMemoryCapacityGb(specs.TotalRamBytes, "")
            });
        }

        if (!string.IsNullOrWhiteSpace(specs.MotherboardName))
            SpecRows.Add(new HardwareSpecRow { Label = Loc.T("ui.hardware.spec_mobo"), Value = specs.MotherboardName });

        if (specs.StorageDrives.Length > 0)
        {
            var driveStrings = new List<string>(specs.StorageDrives.Length);
            foreach (StorageDriveSpec d in specs.StorageDrives)
            {
                string cap = double.IsFinite(d.CapacityBytes) && d.CapacityBytes > 0
                    ? $" ({MetricFormatter.FormatStorageCapacity(d.CapacityBytes, "")})"
                    : string.Empty;
                driveStrings.Add($"{d.Model}{cap}");
            }
            SpecRows.Add(new HardwareSpecRow { Label = Loc.T("ui.hardware.spec_storage"), Value = string.Join("  ·  ", driveStrings) });
        }

        if (specs.Displays.Length > 0)
        {
            var dispStrings = new List<string>(specs.Displays.Length);
            foreach (DisplaySpec disp in specs.Displays)
            {
                string hz = disp.RefreshHz > 0 ? $" @ {disp.RefreshHz} Hz" : string.Empty;
                dispStrings.Add($"{disp.Name} ({disp.WidthPixels} × {disp.HeightPixels}{hz})");
            }
            SpecRows.Add(new HardwareSpecRow { Label = Loc.T("ui.hardware.spec_display"), Value = string.Join("  ·  ", dispStrings) });
        }

        if (!string.IsNullOrWhiteSpace(specs.OsName))
            SpecRows.Add(new HardwareSpecRow { Label = Loc.T("ui.hardware.spec_os"), Value = specs.OsName });

        HasSpecs = SpecRows.Count > 0;
    }

    protected override void OnLocaleChanged()
    {
        if (_lastSpecs is not null)
            RebuildSpecRows(_lastSpecs);
        Refresh();
    }

    protected override void DisposeManaged()
    {
        _daemon.StateUpdated -= OnDaemonStateUpdated;
        _copiedBannerCts?.Cancel();
        _copiedBannerCts?.Dispose();
    }
}
