using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Reporting;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase
{
    public const string NavHardware = "hardware";
    public const string NavMonitoring = "monitoring";
    public const string NavReports = "reports";
    public const string NavSettings = "settings";

    private readonly DaemonClientService _daemon;
    private readonly PawnIoCoordinator _pawnIo;

    public MainWindowViewModel(
        LocalizationManager localization,
        DaemonClientService daemon,
        PawnIoCoordinator pawnIo,
        HardwareOverviewViewModel hardware,
        GameMonitoringViewModel monitoring,
        ReportsViewModel reports,
        SettingsViewModel settings)
        : base(localization)
    {
        _daemon = daemon;
        _pawnIo = pawnIo;
        Hardware = hardware;
        Monitoring = monitoring;
        Reports = reports;
        Settings = settings;

        _currentPage = Hardware;
        _daemon.ReportReadyReceived += OnReportReadyReceived;
        _ = Reports.RefreshReportsAsync();
    }

    public HardwareOverviewViewModel Hardware { get; }
    public GameMonitoringViewModel Monitoring { get; }
    public ReportsViewModel Reports { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private string _selectedNavKey = NavHardware;
    [ObservableProperty] private ViewModelBase _currentPage;
    [ObservableProperty] private bool _isSidebarCollapsed;

    [ObservableProperty] private Guid? _readyReportId;
    [ObservableProperty] private string _readyReportTitle = string.Empty;

    public void NavigateTo(string key)
    {
        SelectedNavKey = key;
        CurrentPage = key switch
        {
            NavMonitoring => Monitoring,
            NavReports => Reports,
            NavSettings => Settings,
            _ => Hardware
        };
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    public async Task OpenReportAsync(Guid reportId)
    {
        ReadyReportId = null;
        NavigateTo(NavReports);
        await Task.WhenAll(Reports.LoadReportByIdAsync(reportId), Reports.RefreshReportsAsync());
    }

    [RelayCommand]
    private async Task OpenReadyReportAsync()
    {
        if (ReadyReportId is not { } id)
            return;
        await OpenReportAsync(id);
    }

    [RelayCommand]
    private void DismissReadyReport() => ReadyReportId = null;

    private void OnReportReadyReceived(ReportNotice notice)
    {
        ReadyReportId = notice.ReportId;
        ReadyReportTitle = Loc.T("ui.report.ready");
    }

    protected override void OnLocaleChanged()
    {
        if (ReadyReportId is not null)
            ReadyReportTitle = Loc.T("ui.report.ready");
    }

    protected override void DisposeManaged()
    {
        _daemon.ReportReadyReceived -= OnReportReadyReceived;
        Hardware.Dispose();
        Monitoring.Dispose();
        Reports.Dispose();
        Settings.Dispose();
        _pawnIo.Dispose();
    }
}
