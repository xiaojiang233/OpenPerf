using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

/// <summary>GamePP-style monitoring page: master switches, 4-corner/size OSD designer, and simple game blacklist/whitelist.</summary>
public sealed partial class GameMonitoringViewModel : ViewModelBase
{
    private readonly ConfigPersistenceService _configService;
    private readonly DaemonClientService _daemon;
    private bool _suppressSync;

    public GameMonitoringViewModel(
        LocalizationManager localization,
        ConfigPersistenceService configService,
        DaemonClientService daemon)
        : base(localization)
    {
        _configService = configService;
        _daemon = daemon;

        CornerOptions =
        [
            new(OverlayCorner.TopLeft, "ui.monitoring.corner_tl", Loc.T("ui.monitoring.corner_tl")),
            new(OverlayCorner.TopCenter, "ui.monitoring.corner_tc", Loc.T("ui.monitoring.corner_tc")),
            new(OverlayCorner.TopRight, "ui.monitoring.corner_tr", Loc.T("ui.monitoring.corner_tr")),
            new(OverlayCorner.BottomLeft, "ui.monitoring.corner_bl", Loc.T("ui.monitoring.corner_bl")),
            new(OverlayCorner.BottomRight, "ui.monitoring.corner_br", Loc.T("ui.monitoring.corner_br"))
        ];

        FontSizeOptions =
        [
            new(OverlayFontSize.Small, "ui.monitoring.fontsize_small", Loc.T("ui.monitoring.fontsize_small")),
            new(OverlayFontSize.Medium, "ui.monitoring.fontsize_medium", Loc.T("ui.monitoring.fontsize_medium")),
            new(OverlayFontSize.Large, "ui.monitoring.fontsize_large", Loc.T("ui.monitoring.fontsize_large"))
        ];

        OsdSensorOptions = BuildOsdSensorOptions(OsdSensorMask.Default);
        foreach (OsdSensorOption opt in OsdSensorOptions)
            opt.PropertyChanged += OnOsdOptionPropertyChanged;

        LoadFromConfig(_daemon.LatestConfig ?? _configService.LoadLocalOrDefault());
        _daemon.StateUpdated += OnDaemonStateUpdated;
    }

    public ObservableCollection<OsdCornerOption> CornerOptions { get; }
    public ObservableCollection<OsdFontSizeOption> FontSizeOptions { get; }
    public ObservableCollection<OsdSensorOption> OsdSensorOptions { get; }
    public ObservableCollection<OsdPreviewSegment> PreviewSegments { get; } = new();
    public ObservableCollection<GameRuleItem> GameRules { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewOverlayOpacity))]
    private bool _enableOverlay = true;
    [ObservableProperty] private bool _enableOsdPixelShift;
    [ObservableProperty] private bool _autoRecordOnGameStart = true;
    [ObservableProperty] private bool _autoOpenReportOnExit = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTopLeft))]
    [NotifyPropertyChangedFor(nameof(IsTopCenter))]
    [NotifyPropertyChangedFor(nameof(IsTopRight))]
    [NotifyPropertyChangedFor(nameof(IsBottomLeft))]
    [NotifyPropertyChangedFor(nameof(IsBottomRight))]
    [NotifyPropertyChangedFor(nameof(PreviewHorizontalAlignment))]
    [NotifyPropertyChangedFor(nameof(PreviewVerticalAlignment))]
    private OverlayCorner _selectedCorner = OverlayCorner.TopCenter;

    public bool IsTopLeft => SelectedCorner == OverlayCorner.TopLeft;
    public bool IsTopCenter => SelectedCorner == OverlayCorner.TopCenter;
    public bool IsTopRight => SelectedCorner == OverlayCorner.TopRight;
    public bool IsBottomLeft => SelectedCorner == OverlayCorner.BottomLeft;
    public bool IsBottomRight => SelectedCorner == OverlayCorner.BottomRight;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSmallFont))]
    [NotifyPropertyChangedFor(nameof(IsMediumFont))]
    [NotifyPropertyChangedFor(nameof(IsLargeFont))]
    [NotifyPropertyChangedFor(nameof(PreviewPillPadding))]
    [NotifyPropertyChangedFor(nameof(PreviewPillHeight))]
    private OverlayFontSize _selectedFontSize = OverlayFontSize.Medium;

    public bool IsSmallFont => SelectedFontSize == OverlayFontSize.Small;
    public bool IsMediumFont => SelectedFontSize == OverlayFontSize.Medium;
    public bool IsLargeFont => SelectedFontSize == OverlayFontSize.Large;

    public HorizontalAlignment PreviewHorizontalAlignment => SelectedCorner switch
    {
        OverlayCorner.TopCenter => HorizontalAlignment.Center,
        OverlayCorner.TopRight or OverlayCorner.BottomRight => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Left
    };

    public VerticalAlignment PreviewVerticalAlignment => SelectedCorner switch
    {
        OverlayCorner.BottomLeft or OverlayCorner.BottomRight => VerticalAlignment.Bottom,
        _ => VerticalAlignment.Top
    };

    public Thickness PreviewPillPadding => SelectedFontSize switch
    {
        OverlayFontSize.Small => new Thickness(10, 0),
        OverlayFontSize.Large => new Thickness(17, 0),
        _ => new Thickness(14, 0)
    };

    public double PreviewPillHeight => SelectedFontSize switch
    {
        OverlayFontSize.Small => 26,
        OverlayFontSize.Large => 38,
        _ => 32
    };

    public double PreviewOverlayOpacity => EnableOverlay ? 1.0 : 0.42;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWhitelistMode))]
    [NotifyPropertyChangedFor(nameof(FilterModeHintText))]
    private bool _isBlacklistMode = true;

    public bool IsWhitelistMode => !IsBlacklistMode;
    public string FilterModeHintText => IsBlacklistMode
        ? Loc.T("ui.monitoring.mode_hint_blacklist")
        : Loc.T("ui.monitoring.mode_hint_whitelist");

    partial void OnEnableOverlayChanged(bool value)
    {
        RebuildPreviewSegments();
        TriggerSync();
    }
    partial void OnEnableOsdPixelShiftChanged(bool value) => TriggerSync();
    partial void OnAutoRecordOnGameStartChanged(bool value) => TriggerSync();
    partial void OnAutoOpenReportOnExitChanged(bool value) => TriggerSync();
    partial void OnSelectedCornerChanged(OverlayCorner value) => TriggerSync();
    partial void OnSelectedFontSizeChanged(OverlayFontSize value)
    {
        RebuildPreviewSegments();
        TriggerSync();
    }

    [RelayCommand]
    private void SelectCorner(OverlayCorner corner) => SelectedCorner = corner;

    [RelayCommand]
    private void SelectFontSize(OverlayFontSize size) => SelectedFontSize = size;

    [RelayCommand]
    private void ApplyOsdPreset(string preset)
    {
        OsdSensorMask target = preset switch
        {
            "minimal" => OsdSensorMask.Minimal,
            "all" => OsdSensorMask.All,
            _ => OsdSensorMask.Default
        };

        _suppressSync = true;
        try
        {
            foreach (OsdSensorOption opt in OsdSensorOptions)
                opt.IsEnabled = (target & opt.Flag) == opt.Flag;
        }
        finally
        {
            _suppressSync = false;
        }
        OnPropertyChanged(nameof(PreviewPillPadding));
        OnPropertyChanged(nameof(PreviewPillHeight));
        RebuildPreviewSegments();
        TriggerSync();
    }

    [RelayCommand]
    private void SelectFilterMode(string mode)
    {
        bool nextBlacklist = !string.Equals(mode, "whitelist", StringComparison.OrdinalIgnoreCase);
        if (IsBlacklistMode == nextBlacklist)
            return;

        IsBlacklistMode = nextBlacklist;
        TriggerFilterSync();
    }

    public void AddExecutableRule(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return;

        string normalized = executablePath.Trim();
        foreach (GameRuleItem existing in GameRules)
        {
            if (string.Equals(existing.ExecutablePath, normalized, StringComparison.OrdinalIgnoreCase))
                return;
        }

        // Subprocess inheritance and filename fallback are always enabled silently in backend.
        GameRules.Add(GameRuleItem.FromModel(new ProcessFilterRule(normalized, MatchByFileNameFallback: true, IncludeChildProcesses: true)));
        TriggerFilterSync();
    }

    public void RemoveRule(GameRuleItem item)
    {
        if (GameRules.Remove(item))
            TriggerFilterSync();
    }

    [RelayCommand]
    private void RestoreDefaultBlacklist()
    {
        _suppressSync = true;
        try
        {
            LoadFilter(ProcessFilterConfig.CreateDefault());
        }
        finally
        {
            _suppressSync = false;
        }
        TriggerFilterSync();
    }

    private void OnOsdOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSync && e.PropertyName == nameof(OsdSensorOption.IsEnabled))
        {
            RebuildPreviewSegments();
            TriggerSync();
        }
    }

    private void OnDaemonStateUpdated()
    {
        if (_daemon.LatestConfig is { } cfg)
        {
            _suppressSync = true;
            try
            {
                if (EnableOverlay != cfg.EnableOverlay)
                    EnableOverlay = cfg.EnableOverlay;
                EnableOsdPixelShift = cfg.EnableOsdPixelShift;
                if (AutoRecordOnGameStart != cfg.AutoRecordOnGameStart)
                    AutoRecordOnGameStart = cfg.AutoRecordOnGameStart;
                if (AutoOpenReportOnExit != cfg.AutoOpenReportOnExit)
                    AutoOpenReportOnExit = cfg.AutoOpenReportOnExit;
                if (SelectedCorner != cfg.OverlayCorner)
                    SelectedCorner = cfg.OverlayCorner;
                if (SelectedFontSize != cfg.OverlayFontSize)
                    SelectedFontSize = cfg.OverlayFontSize;
            }
            finally
            {
                _suppressSync = false;
            }
        }
    }

    private void LoadFromConfig(MonitorConfig cfg)
    {
        _suppressSync = true;
        try
        {
            EnableOverlay = cfg.EnableOverlay;
            EnableOsdPixelShift = cfg.EnableOsdPixelShift;
            AutoRecordOnGameStart = cfg.AutoRecordOnGameStart;
            AutoOpenReportOnExit = cfg.AutoOpenReportOnExit;
            SelectedCorner = cfg.OverlayCorner;
            SelectedFontSize = cfg.OverlayFontSize;
            foreach (OsdSensorOption opt in OsdSensorOptions)
                opt.IsEnabled = (cfg.OsdSensors & opt.Flag) == opt.Flag;
            LoadFilter(cfg.ProcessFilter ?? ProcessFilterConfig.CreateDefault());
        }
        finally
        {
            _suppressSync = false;
        }
        RebuildPreviewSegments();
    }

    private void LoadFilter(ProcessFilterConfig filter)
    {
        IsBlacklistMode = filter.FilterMode == FilterMode.Blacklist;
        GameRules.Clear();
        foreach (ProcessFilterRule rule in filter.EffectiveRules)
            GameRules.Add(GameRuleItem.FromModel(rule));
    }

    private void TriggerSync()
    {
        if (_suppressSync)
            return;

        MonitorConfig baseCfg = _daemon.LatestConfig ?? _configService.LoadLocalOrDefault();
        MonitorConfig updated = baseCfg with
        {
            EnableOverlay = EnableOverlay,
            EnableOsdPixelShift = EnableOsdPixelShift,
            AutoRecordOnGameStart = AutoRecordOnGameStart,
            AutoOpenReportOnExit = AutoRecordOnGameStart && AutoOpenReportOnExit,
            OverlayCorner = SelectedCorner,
            OverlayFontSize = SelectedFontSize,
            OsdSensors = BuildOsdMask()
        };
        _ = _daemon.SetConfigAsync(updated);
    }

    private void TriggerFilterSync()
    {
        if (_suppressSync)
            return;

        var rules = new List<ProcessFilterRule>(GameRules.Count);
        foreach (GameRuleItem item in GameRules)
            rules.Add(item.ToModel());

        var filter = new ProcessFilterConfig(
            IsBlacklistMode ? FilterMode.Blacklist : FilterMode.Whitelist,
            rules.ToArray());
        _ = _daemon.SetProcessFilterAsync(filter);
    }

    private OsdSensorMask BuildOsdMask()
    {
        OsdSensorMask mask = OsdSensorMask.None;
        foreach (OsdSensorOption opt in OsdSensorOptions)
        {
            if (opt.IsEnabled)
                mask |= opt.Flag;
        }
        return mask;
    }

    private ObservableCollection<OsdSensorOption> BuildOsdSensorOptions(OsdSensorMask initial) =>
    [
        CreateOsdOpt(OsdSensorMask.Fps, "ui.monitoring.osd_fps", initial),
        CreateOsdOpt(OsdSensorMask.OnePercentLow, "ui.monitoring.osd_low_1", initial),
        CreateOsdOpt(OsdSensorMask.P99FrameTime, "ui.monitoring.osd_p99", initial),
        CreateOsdOpt(OsdSensorMask.CpuUtilization, "ui.monitoring.osd_cpu_util", initial),
        CreateOsdOpt(OsdSensorMask.CpuTemperature, "ui.monitoring.osd_cpu_temp", initial),
        CreateOsdOpt(OsdSensorMask.CpuClock, "ui.monitoring.osd_cpu_clock", initial),
        CreateOsdOpt(OsdSensorMask.CpuPower, "ui.monitoring.osd_cpu_power", initial),
        CreateOsdOpt(OsdSensorMask.GpuUtilization, "ui.monitoring.osd_gpu_util", initial),
        CreateOsdOpt(OsdSensorMask.GpuTemperature, "ui.monitoring.osd_gpu_temp", initial),
        CreateOsdOpt(OsdSensorMask.GpuClock, "ui.monitoring.osd_gpu_clock", initial),
        CreateOsdOpt(OsdSensorMask.GpuVram, "ui.monitoring.osd_gpu_vram", initial),
        CreateOsdOpt(OsdSensorMask.GpuPower, "ui.monitoring.osd_gpu_power", initial),
        CreateOsdOpt(OsdSensorMask.RamUsage, "ui.monitoring.osd_ram", initial),
        CreateOsdOpt(OsdSensorMask.WallPower, "ui.monitoring.osd_wall_power", initial),
        CreateOsdOpt(OsdSensorMask.Battery, "ui.monitoring.osd_battery", initial),
        CreateOsdOpt(OsdSensorMask.Network, "ui.monitoring.osd_network", initial),
        CreateOsdOpt(OsdSensorMask.RecordingEnergy, "ui.monitoring.osd_recording_energy", initial)
    ];

    private OsdSensorOption CreateOsdOpt(OsdSensorMask flag, string key, OsdSensorMask initial) =>
        new(flag, key, Loc.T(key), (initial & flag) == flag);

    private void RebuildPreviewSegments()
    {
        const string MutedHex = "#B0BFD4";
        const string PrimaryHex = "#F5FAFF";
        const string AccentHex = "#61EDC7";
        const string AlertHex = "#FF7070";

        (double labelSize, double valueSize, double dividerGap, double dividerHeight) = SelectedFontSize switch
        {
            OverlayFontSize.Small => (10.5, 11.0, 7.0, 12.0),
            OverlayFontSize.Large => (14.5, 15.5, 11.0, 24.0),
            _ => (12.5, 13.0, 9.0, 18.0)
        };

        var segs = new List<OsdPreviewSegment>(24);

        void AddSeg(string text, bool bold, string hex, bool dividerBefore, double rightGap, double leftGap = 0)
        {
            segs.Add(new OsdPreviewSegment
            {
                ShowDivider = dividerBefore,
                DividerMargin = new Thickness(dividerGap, 0, dividerGap, 0),
                DividerHeight = dividerHeight,
                Text = text,
                ColorHex = hex,
                FontSize = bold ? valueSize : labelSize,
                FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
                TextMargin = new Thickness(leftGap, 0, rightGap, 0)
            });
        }

        if (!EnableOverlay)
        {
            AddSeg(Loc.T("ui.monitoring.preview_off"), false, MutedHex, false, 0);
            ApplyPreviewSegments(segs);
            return;
        }

        OsdSensorMask mask = BuildOsdMask();
        if (mask == OsdSensorMask.None)
        {
            AddSeg(Loc.T("ui.monitoring.preview_off"), false, MutedHex, false, 0);
            ApplyPreviewSegments(segs);
            return;
        }

        // 1. Frame metrics (FPS, 1% Low, P99)
        if ((mask & OsdSensorMask.Fps) != 0)
        {
            AddSeg(Loc.T("osd.fps"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("144", true, AccentHex, false, 0);
        }
        if ((mask & OsdSensorMask.OnePercentLow) != 0)
        {
            AddSeg(Loc.T("osd.low_1_percent"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("118", true, PrimaryHex, false, 0);
        }
        if ((mask & OsdSensorMask.P99FrameTime) != 0)
        {
            AddSeg(Loc.T("osd.p99"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("8ms", true, PrimaryHex, false, 0);
        }

        // 2. CPU grouped under single "CPU" label (exact Direct2DOverlayRenderer layout)
        bool cpuUtil = (mask & OsdSensorMask.CpuUtilization) != 0;
        bool cpuClock = (mask & OsdSensorMask.CpuClock) != 0;
        bool cpuTemp = (mask & OsdSensorMask.CpuTemperature) != 0;
        bool cpuPower = (mask & OsdSensorMask.CpuPower) != 0;
        if (cpuUtil || cpuClock || cpuTemp || cpuPower)
        {
            AddSeg("CPU", false, MutedHex, segs.Count > 0, 5);
            if (cpuUtil) AddSeg("42%", true, PrimaryHex, false, (cpuClock || cpuTemp || cpuPower) ? 6 : 0);
            if (cpuClock) AddSeg("4525MHz", true, PrimaryHex, false, (cpuTemp || cpuPower) ? 6 : 0);
            if (cpuTemp) AddSeg("58°C", true, PrimaryHex, false, cpuPower ? 6 : 0);
            if (cpuPower) AddSeg("54W", true, PrimaryHex, false, 0);
        }

        // 3. GPU grouped under single "GPU" label
        bool gpuUtil = (mask & OsdSensorMask.GpuUtilization) != 0;
        bool gpuTemp = (mask & OsdSensorMask.GpuTemperature) != 0;
        bool gpuClock = (mask & OsdSensorMask.GpuClock) != 0;
        bool gpuVram = (mask & OsdSensorMask.GpuVram) != 0;
        bool gpuPower = (mask & OsdSensorMask.GpuPower) != 0;
        if (gpuUtil || gpuTemp || gpuClock || gpuVram || gpuPower)
        {
            AddSeg("GPU", false, MutedHex, segs.Count > 0, 5);
            if (gpuUtil) AddSeg("78%", true, PrimaryHex, false, (gpuTemp || gpuClock || gpuVram || gpuPower) ? 6 : 0);
            if (gpuTemp) AddSeg("59°C", true, PrimaryHex, false, (gpuClock || gpuVram || gpuPower) ? 6 : 0);
            if (gpuClock) AddSeg("2640MHz", true, PrimaryHex, false, (gpuVram || gpuPower) ? 6 : 0);
            if (gpuVram) AddSeg("6.4G", true, PrimaryHex, false, gpuPower ? 6 : 0);
            if (gpuPower) AddSeg("149W", true, AccentHex, false, 0);
        }

        // 4. RAM
        if ((mask & OsdSensorMask.RamUsage) != 0)
        {
            AddSeg(Loc.T("osd.ram"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("14.6G", true, PrimaryHex, false, 5);
            AddSeg("46%", false, MutedHex, false, 0);
        }

        // 5. Network
        if ((mask & OsdSensorMask.Network) != 0)
        {
            AddSeg(Loc.T("osd.net"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("↓1.9MB/s", true, PrimaryHex, false, 6);
            AddSeg("↑246KB/s", true, PrimaryHex, false, 0);
        }

        // 6. Battery
        if ((mask & OsdSensorMask.Battery) != 0)
        {
            AddSeg(Loc.T("osd.battery_short"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("84%", true, PrimaryHex, false, 6);
            AddSeg("-18W", true, PrimaryHex, false, 0);
        }

        // 7. Wall Power Estimate
        if ((mask & OsdSensorMask.WallPower) != 0)
        {
            AddSeg(Loc.T("osd.wall_estimate"), false, MutedHex, segs.Count > 0, 5);
            AddSeg("282W", true, AccentHex, false, 0);
        }

        // 8. Recording & Cumulative Energy
        if ((mask & OsdSensorMask.RecordingEnergy) != 0)
        {
            AddSeg("●", true, AlertHex, segs.Count > 0, 4);
            AddSeg(Loc.T("osd.recording"), true, AlertHex, false, 0);
            AddSeg(Loc.T("osd.energy_kwh"), false, MutedHex, false, 5, leftGap: 6);
            AddSeg("0.01400kWh", true, PrimaryHex, false, 0);
            AddSeg(Loc.T("osd.co2"), false, MutedHex, false, 5, leftGap: 6);
            AddSeg("7.5g", true, PrimaryHex, false, 0);
        }

        ApplyPreviewSegments(segs);
    }

    private void ApplyPreviewSegments(List<OsdPreviewSegment> segs)
    {
        PreviewSegments.Clear();
        foreach (OsdPreviewSegment seg in segs)
            PreviewSegments.Add(seg);
    }

    protected override void OnLocaleChanged()
    {
        foreach (OsdCornerOption c in CornerOptions)
            c.Label = Loc.T(c.LabelKey);
        foreach (OsdFontSizeOption f in FontSizeOptions)
            f.Label = Loc.T(f.LabelKey);
        foreach (OsdSensorOption opt in OsdSensorOptions)
            opt.Label = Loc.T(opt.LabelKey);
        OnPropertyChanged(nameof(FilterModeHintText));
        RebuildPreviewSegments();
    }

    protected override void DisposeManaged()
    {
        _daemon.StateUpdated -= OnDaemonStateUpdated;
        foreach (OsdSensorOption opt in OsdSensorOptions)
            opt.PropertyChanged -= OnOsdOptionPropertyChanged;
    }
}
