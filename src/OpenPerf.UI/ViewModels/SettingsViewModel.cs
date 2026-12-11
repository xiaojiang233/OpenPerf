using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Models;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

/// <summary>Minimalist Settings page: General (Language, Autostart, Hotkeys), PawnIO Driver, Electricity & Carbon, Advanced Expander, and About/Licenses.</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    public const string ProjectRepositoryUrl = "https://github.com/xiaojiang233/OpenPerf";

    private readonly ConfigPersistenceService _configService;
    private readonly DaemonClientService _daemon;
    private CancellationTokenSource? _copiedRepoCts;
    private bool _suppressSync;
    private bool _syncedFromDaemon;

    public SettingsViewModel(
        LocalizationManager localization,
        ConfigPersistenceService configService,
        DaemonClientService daemon,
        PawnIoCoordinator pawnIo)
        : base(localization)
    {
        _configService = configService;
        _daemon = daemon;
        PawnIo = pawnIo;
        AppVersionText = ResolveAppVersionText();

        LocaleOptions =
        [
            new("auto", "ui.settings.locale_auto", Loc.T("ui.settings.locale_auto")),
            new("en-US", "ui.settings.locale_en", Loc.T("ui.settings.locale_en")),
            new("zh-CN", "ui.settings.locale_zh", Loc.T("ui.settings.locale_zh")),
            new("ja-JP", "ui.settings.locale_ja", Loc.T("ui.settings.locale_ja"))
        ];

        RecordingFormatOptions =
        [
            new(RecordingFormats.Both, "ui.settings.format_both", Loc.T("ui.settings.format_both")),
            new(RecordingFormats.Csv, "ui.settings.format_csv", Loc.T("ui.settings.format_csv")),
            new(RecordingFormats.Sqlite, "ui.settings.format_sqlite", Loc.T("ui.settings.format_sqlite"))
        ];

        PumpChannelOptions = BuildPumpChannelOptions();
        ThirdPartyDependencies = BuildThirdPartyDependencies();

        _suppressSync = true;
        try
        {
            _isAutostartEnabled = WindowsAutostartService.IsEnabled();
            LoadFromConfig(_daemon.LatestConfig ?? _configService.LoadLocalOrDefault());
        }
        finally
        {
            _suppressSync = false;
        }

        _daemon.StateUpdated += OnDaemonStateUpdated;
    }

    public PawnIoCoordinator PawnIo { get; }
    public bool IsWindowsPlatform => OperatingSystem.IsWindows();
    public string RepositoryUrl => ProjectRepositoryUrl;
    public string AppVersionText { get; }

    public event Action<string>? CopyTextToClipboardRequested;

    public ObservableCollection<LocaleOption> LocaleOptions { get; }
    public ObservableCollection<RecordingFormatOption> RecordingFormatOptions { get; }
    public ObservableCollection<PumpChannelOption> PumpChannelOptions { get; }
    public ObservableCollection<ThirdPartyLicenseItem> ThirdPartyDependencies { get; }

    // General
    [ObservableProperty] private LocaleOption? _selectedLocaleOption;
    [ObservableProperty] private bool _isAutostartEnabled;
    [ObservableProperty] private bool _isUpdatingAutostart;
    [ObservableProperty] private bool _enableHotkeys = true;

    // Driver (PawnIO switch + status badge via PawnIoCoordinator)
    [ObservableProperty] private bool _enablePawnIoSensors;

    // Electricity & Carbon
    [ObservableProperty] private double? _electricityPricePerKwh = 0.60;
    [ObservableProperty] private double? _carbonIntensityKgPerKwh = 0.5366;

    // Advanced Expander
    [ObservableProperty] private int? _sensorIntervalMs = 1500;
    [ObservableProperty] private int? _framePollIntervalMs = 8;
    [ObservableProperty] private int? _overlayRefreshIntervalMs = 2000;
    [ObservableProperty] private bool _overlayGameWindowsOnly = true;
    [ObservableProperty] private bool _enableGpuPowerPolling;
    [ObservableProperty] private double? _systemBaseOverheadWatts = 45.0;
    [ObservableProperty] private double? _psuEfficiency = 0.88;
    [ObservableProperty] private PumpChannelOption? _selectedPumpChannelOption;
    [ObservableProperty] private int? _autoStartDelaySeconds = 5;
    [ObservableProperty] private int? _autoStopGraceSeconds = 15;
    [ObservableProperty] private RecordingFormatOption? _selectedRecordingFormatOption;
    [ObservableProperty] private string _recordingDirectory = string.Empty;

    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _isStatusError;
    [ObservableProperty] private bool _repoCopiedRecently;

    partial void OnSelectedLocaleOptionChanged(LocaleOption? value)
    {
        if (_suppressSync || value is null)
            return;

        _ = ApplyLocaleLiveAsync(value.Code);
    }

    partial void OnIsAutostartEnabledChanged(bool value)
    {
        if (_suppressSync)
            return;
        _ = ApplyAutostartAsync(value);
    }

    private async Task ApplyAutostartAsync(bool enabled)
    {
        IsUpdatingAutostart = true;
        try
        {
            if (await Task.Run(() => WindowsAutostartService.SetEnabled(enabled)))
                return;

            _suppressSync = true;
            try { IsAutostartEnabled = !enabled; }
            finally { _suppressSync = false; }
            IsStatusError = true;
            StatusMessage = Loc.T("ui.settings.autostart_error");
        }
        finally
        {
            IsUpdatingAutostart = false;
        }
    }

    partial void OnEnableHotkeysChanged(bool value) => _ = ApplyFieldsToDaemonAsync(showBanner: false);

    partial void OnEnablePawnIoSensorsChanged(bool value)
    {
        if (_suppressSync)
            return;
        _ = TogglePawnIoSensorsAsync(value);
    }

    partial void OnOverlayGameWindowsOnlyChanged(bool value) => _ = ApplyFieldsToDaemonAsync(showBanner: false);
    partial void OnEnableGpuPowerPollingChanged(bool value) => _ = ApplyFieldsToDaemonAsync(showBanner: false);
    partial void OnSelectedPumpChannelOptionChanged(PumpChannelOption? value) => _ = ApplyFieldsToDaemonAsync(showBanner: false);
    partial void OnSelectedRecordingFormatOptionChanged(RecordingFormatOption? value) => _ = ApplyFieldsToDaemonAsync(showBanner: false);

    public void SetRecordingDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        RecordingDirectory = path;
        _ = ApplyFieldsToDaemonAsync(showBanner: true);
    }

    [RelayCommand]
    private async Task ApplyBillingAndAdvancedAsync() => await ApplyFieldsToDaemonAsync(showBanner: true);

    [RelayCommand]
    private async Task RestoreDefaultsAsync()
    {
        var defaults = new MonitorConfig();
        _suppressSync = true;
        try
        {
            LoadFromConfig(defaults);
        }
        finally
        {
            _suppressSync = false;
        }
        await ApplyConfigModelAsync(defaults, showBanner: true);
    }

    [RelayCommand]
    private void CopyRepositoryUrl()
    {
        CopyTextToClipboardRequested?.Invoke(ProjectRepositoryUrl);
        _copiedRepoCts?.Cancel();
        _copiedRepoCts?.Dispose();
        _copiedRepoCts = new CancellationTokenSource();
        RepoCopiedRecently = true;
        _ = HideRepoCopiedAfterDelayAsync(_copiedRepoCts.Token);
    }

    [RelayCommand]
    private void OpenRepository() => LaunchExternalUrl(ProjectRepositoryUrl);

    [RelayCommand]
    private void OpenLicense() => OpenLocalDocOrUrl("LICENSE", $"{ProjectRepositoryUrl}/blob/main/LICENSE");

    [RelayCommand]
    private void OpenThirdPartyNotices() => OpenLocalDocOrUrl("THIRD_PARTY_LICENSES.md", $"{ProjectRepositoryUrl}/blob/main/THIRD_PARTY_LICENSES.md");

    public static void LaunchExternalUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return;

        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenLocalDocOrUrl(string fileName, string fallbackUrl)
    {
        string localPath = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(localPath))
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
                    {
                        UseShellExecute = false
                    };
                    start.ArgumentList.Add(localPath);
                    using Process? editor = Process.Start(start);
                    return;
                }

                using Process? process = Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
                return;
            }
            catch { }
        }

        LaunchExternalUrl(fallbackUrl);
    }

    private async Task HideRepoCopiedAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(2000, ct);
            RepoCopiedRecently = false;
        }
        catch (OperationCanceledException) { }
    }

    private static string ResolveAppVersionText()
    {
        Assembly asm = typeof(SettingsViewModel).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            return $"v{infoVer}";
        }

        Version? ver = asm.GetName().Version;
        return ver is not null ? $"v{ver.ToString(3)}" : "v1.0.0";
    }

    private ObservableCollection<ThirdPartyLicenseItem> BuildThirdPartyDependencies() =>
    [
        new("Avalonia", "12.1.3", "MIT", "ui.dep.avalonia", Loc.T("ui.dep.avalonia"), "https://avaloniaui.net/"),
        new("Semi.Avalonia", "12.1.0.2", "MIT", "ui.dep.semi", Loc.T("ui.dep.semi"), "https://github.com/irihitech/Semi.Avalonia"),
        new("Irihi.Ursa", "2.3.2", "MIT", "ui.dep.ursa", Loc.T("ui.dep.ursa"), "https://github.com/irihitech/Ursa.Avalonia"),
        new("ScottPlot.Avalonia", "5.1.59", "MIT", "ui.dep.scottplot", Loc.T("ui.dep.scottplot"), "https://scottplot.net/"),
        new("Lucide.Avalonia / Lucide Icons", "0.2.34", "MIT / ISC", "ui.dep.lucide", Loc.T("ui.dep.lucide"), "https://lucide.dev/"),
        new("CommunityToolkit.Mvvm", "8.4.2", "MIT", "ui.dep.mvvm", Loc.T("ui.dep.mvvm"), "https://github.com/CommunityToolkit/dotnet"),
        new("Microsoft.Data.Sqlite & SQLitePCLRaw", "10.0.15 / 2.1.13", "MIT / Apache-2.0", "ui.dep.sqlite", Loc.T("ui.dep.sqlite"), "https://github.com/ericsink/SQLitePCL.raw"),
        new("SkiaSharp & HarfBuzzSharp", "3.119.4 / 8.3.1.3", "MIT", "ui.dep.skia", Loc.T("ui.dep.skia"), "https://github.com/mono/SkiaSharp"),
        new("Google ANGLE & Inter Font", "2.1 / 4.x", "BSD-3-Clause / OFL-1.1", "ui.dep.angle_inter", Loc.T("ui.dep.angle_inter"), "https://rsms.me/inter/"),
        new("Intel PresentMon & IGCL", "Runtime ABI", "MIT", "ui.dep.presentmon", Loc.T("ui.dep.presentmon"), "https://github.com/GameTechDev/PresentMon"),
        new("PawnIO & PawnIO.Modules", "Optional Driver", "GPL-2.0+ / LGPL-2.1+", "ui.dep.pawnio", Loc.T("ui.dep.pawnio"), "https://github.com/namazso/PawnIO"),
        new("AMD ADLX Integration", "Optional SDK", "AMD ADLX SDK", "ui.dep.adlx", Loc.T("ui.dep.adlx"), "https://github.com/GPUOpen-LibrariesAndSDKs/ADLX")
    ];

    private async Task TogglePawnIoSensorsAsync(bool enabled)
    {
        if (PawnIo.Status == PawnIoStatus.NotInstalled && enabled)
        {
            await PawnIo.InstallDriverCommand.ExecuteAsync(null);
            _suppressSync = true;
            try
            {
                EnablePawnIoSensors = PawnIo.Status == PawnIoStatus.Active;
            }
            finally
            {
                _suppressSync = false;
            }
            return;
        }

        IpcCommandResult res = await _daemon.ReloadPawnIoAsync(enable: enabled);
        if (!res.Ok)
            await ApplyFieldsToDaemonAsync(showBanner: false);
    }

    private async Task ApplyLocaleLiveAsync(string localeCode)
    {
        MonitorConfig updated = BuildConfigFromFields() with { Locale = localeCode };
        try
        {
            updated.Validate();
            _configService.Save(updated);
        }
        catch { }

        Loc.SetLocale(localeCode);
        await _daemon.SetLocaleAsync(localeCode);
    }

    private async Task ApplyFieldsToDaemonAsync(bool showBanner)
    {
        if (_suppressSync)
            return;

        try
        {
            MonitorConfig updated = BuildConfigFromFields();
            updated.Validate();
            await ApplyConfigModelAsync(updated, showBanner);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            IsStatusError = true;
            StatusMessage = Loc.Format("ui.settings.save_error", ex.Message);
        }
    }

    private async Task ApplyConfigModelAsync(MonitorConfig config, bool showBanner)
    {
        IpcCommandResult res = await _daemon.SetConfigAsync(config);
        if (showBanner)
        {
            IsStatusError = !res.Ok;
            StatusMessage = res.Ok
                ? Loc.T("ui.settings.saved")
                : Loc.Format("ui.settings.save_error", res.ErrorMessage ?? string.Empty);
        }
    }

    private void OnDaemonStateUpdated()
    {
        if (_syncedFromDaemon)
        {
            bool pawnEnabled = (_daemon.LatestConfig?.EnablePawnIoHardwareSensors == true) ||
                               (_daemon.LatestConfig?.EnablePawnIoCpuTemp == true);
            if (!_suppressSync && EnablePawnIoSensors != pawnEnabled)
            {
                _suppressSync = true;
                try { EnablePawnIoSensors = pawnEnabled; }
                finally { _suppressSync = false; }
            }
            return;
        }

        if (_daemon.LatestConfig is { } liveCfg)
        {
            _syncedFromDaemon = true;
            _suppressSync = true;
            try
            {
                LoadFromConfig(liveCfg);
            }
            finally
            {
                _suppressSync = false;
            }
        }
    }

    private void LoadFromConfig(MonitorConfig cfg)
    {
        SelectedLocaleOption = LocaleOptions.FirstOrDefault(o =>
            string.Equals(o.Code, cfg.Locale, StringComparison.OrdinalIgnoreCase)) ?? LocaleOptions[0];
        EnableHotkeys = cfg.EnableHotkeys;
        EnablePawnIoSensors = cfg.EnablePawnIoHardwareSensors || cfg.EnablePawnIoCpuTemp;
        ElectricityPricePerKwh = cfg.ElectricityPricePerKwh;
        CarbonIntensityKgPerKwh = cfg.CarbonIntensityKgPerKwh;
        SensorIntervalMs = cfg.SensorIntervalMs;
        FramePollIntervalMs = cfg.FramePollIntervalMs;
        OverlayRefreshIntervalMs = cfg.OverlayRefreshIntervalMs;
        OverlayGameWindowsOnly = cfg.OverlayGameWindowsOnly;
        EnableGpuPowerPolling = cfg.EnableGpuPowerPolling;
        SystemBaseOverheadWatts = cfg.SystemBaseOverheadWatts;
        PsuEfficiency = cfg.PsuEfficiency;
        SelectedPumpChannelOption = PumpChannelOptions.FirstOrDefault(p => p.Channel == cfg.MotherboardPumpChannel)
            ?? PumpChannelOptions[0];
        AutoStartDelaySeconds = cfg.AutoStartDelaySeconds;
        AutoStopGraceSeconds = cfg.AutoStopGraceSeconds;
        SelectedRecordingFormatOption = RecordingFormatOptions.FirstOrDefault(f => f.Format == cfg.RecordingFormats)
            ?? RecordingFormatOptions[0];
        RecordingDirectory = cfg.RecordingDirectory ?? string.Empty;
    }

    private MonitorConfig BuildConfigFromFields() => (_daemon.LatestConfig ?? _configService.LoadLocalOrDefault()) with
    {
        Locale = SelectedLocaleOption?.Code ?? "auto",
        EnableHotkeys = EnableHotkeys,
        EnablePawnIoHardwareSensors = EnablePawnIoSensors,
        EnablePawnIoCpuTemp = EnablePawnIoSensors,
        ElectricityPricePerKwh = ElectricityPricePerKwh,
        CarbonIntensityKgPerKwh = CarbonIntensityKgPerKwh ?? 0.5366,
        SensorIntervalMs = SensorIntervalMs ?? 1500,
        FramePollIntervalMs = FramePollIntervalMs ?? 8,
        OverlayRefreshIntervalMs = OverlayRefreshIntervalMs ?? 2000,
        OverlayGameWindowsOnly = OverlayGameWindowsOnly,
        EnableGpuPowerPolling = EnableGpuPowerPolling,
        SystemBaseOverheadWatts = SystemBaseOverheadWatts ?? 45.0,
        PsuEfficiency = PsuEfficiency ?? 0.88,
        MotherboardPumpChannel = SelectedPumpChannelOption?.Channel ?? -1,
        AutoStartDelaySeconds = AutoStartDelaySeconds ?? 5,
        AutoStopGraceSeconds = AutoStopGraceSeconds ?? 15,
        RecordingFormats = SelectedRecordingFormatOption?.Format ?? RecordingFormats.Both,
        RecordingDirectory = string.IsNullOrWhiteSpace(RecordingDirectory) ? null : RecordingDirectory.Trim()
    };

    private ObservableCollection<PumpChannelOption> BuildPumpChannelOptions()
    {
        var list = new ObservableCollection<PumpChannelOption>
        {
            new(-1, "ui.settings.pump_auto", Loc.T("ui.settings.pump_auto"))
        };
        for (int ch = 0; ch < 8; ch++)
            list.Add(new PumpChannelOption(ch, null, $"Channel {ch}"));
        return list;
    }

    protected override void OnLocaleChanged()
    {
        foreach (LocaleOption opt in LocaleOptions)
            opt.Label = Loc.T(opt.LabelKey);
        foreach (RecordingFormatOption fmt in RecordingFormatOptions)
            fmt.Label = Loc.T(fmt.LabelKey);
        foreach (PumpChannelOption pch in PumpChannelOptions)
        {
            if (pch.LabelKey is { } key)
                pch.Label = Loc.T(key);
        }
        foreach (ThirdPartyLicenseItem dep in ThirdPartyDependencies)
            dep.Role = Loc.T(dep.RoleKey);
        StatusMessage = string.Empty;
    }

    protected override void DisposeManaged()
    {
        _daemon.StateUpdated -= OnDaemonStateUpdated;
        _copiedRepoCts?.Cancel();
        _copiedRepoCts?.Dispose();
    }
}
