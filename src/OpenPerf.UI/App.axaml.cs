using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using OpenPerf.Core.Reporting;
using OpenPerf.UI.Services;
using OpenPerf.UI.ViewModels;
using OpenPerf.UI.Views;

namespace OpenPerf.UI;

public sealed partial class App : Application
{
    private DaemonClientService? _daemonClient;
    private MainWindowViewModel? _mainViewModel;
    private PostGamePopupViewModel? _popupViewModel;
    private PostGamePopupWindow? _activePopupWindow;
    private LocalizationManager? _localization;
    private ReportLoaderService? _reportLoader;
    private SessionLoaderService? _sessionLoader;
    private MainWindow? _mainWindow;
    private UiControlPipeHost? _uiControlHost;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var configService = new ConfigPersistenceService();
            var localization = new LocalizationManager(configService.LoadLocalOrDefault().Locale);
            localization.ApplyThemeLocale(this, localization.CurrentLocale);
            _localization = localization;

            var sessionLoader = new SessionLoaderService();
            var reportLoader = new ReportLoaderService();
            _sessionLoader = sessionLoader;
            _reportLoader = reportLoader;

            if (TryGetFlagValue(desktop.Args, "--report", out string? rawReportArg))
            {
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                _daemonClient = new DaemonClientService(localization, configService, startBackgroundLoops: false);

                PostGamePopupWindow? popup = null;
                _popupViewModel = new PostGamePopupViewModel(
                    localization,
                    _daemonClient,
                    reportLoader,
                    sessionLoader,
                    onViewFullReport: id =>
                    {
                        if (!DaemonLauncherService.TryOpenReportInMainUi(id))
                            LaunchMainUiForReport(id);
                        popup?.Close();
                    },
                    onCloseRequested: () => popup?.Close());

                popup = new PostGamePopupWindow
                {
                    DataContext = _popupViewModel
                };
                desktop.MainWindow = popup;

                if (Guid.TryParse(rawReportArg, out Guid reportId) && reportId != Guid.Empty)
                    _ = _popupViewModel.LoadReportAsync(reportId);
                else if (!string.IsNullOrWhiteSpace(rawReportArg) && File.Exists(rawReportArg))
                    _ = _popupViewModel.LoadReportAsync(Guid.Empty, rawReportArg);
                else
                    _popupViewModel.ShowInvalidIdError(rawReportArg ?? string.Empty);
            }
            else
            {
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                _daemonClient = new DaemonClientService(localization, configService, startBackgroundLoops: true);
                _daemonClient.SetUiActive(true);
                _daemonClient.ReportReadyReceived += OnMainAppReportReady;

                var pawnIo = new PawnIoCoordinator(localization, _daemonClient);
                var hardwareVm = new HardwareOverviewViewModel(localization, _daemonClient, pawnIo);
                var monitoringVm = new GameMonitoringViewModel(localization, configService, _daemonClient);
                var reportsVm = new ReportsViewModel(localization, _daemonClient, reportLoader, sessionLoader, isStandaloneMode: false);
                var settingsVm = new SettingsViewModel(localization, configService, _daemonClient, pawnIo);

                _mainViewModel = new MainWindowViewModel(
                    localization, _daemonClient, pawnIo, hardwareVm, monitoringVm, reportsVm, settingsVm);

                var window = new MainWindow
                {
                    DataContext = _mainViewModel
                };
                window.Closing += (_, _) => _daemonClient?.NotifyUiClosing();
                _mainWindow = window;

                desktop.MainWindow = window;
                _uiControlHost = new UiControlPipeHost(
                    onActivate: () => Dispatcher.UIThread.Post(() => RestoreAndBringToFront(window)),
                    onQuit: () => Dispatcher.UIThread.Post(() =>
                    {
                        CloseActivePopup();
                        desktop.Shutdown(0);
                    }),
                    onOpenReport: reportId => Dispatcher.UIThread.Post(() =>
                    {
                        CloseActivePopup();
                        RestoreAndBringToFront(window);
                        _ = _mainViewModel.OpenReportAsync(reportId);
                    }));

                if (TryGetFlagValue(desktop.Args, "--open-report", out string? openArg) &&
                    Guid.TryParse(openArg, out Guid openReportId) &&
                    openReportId != Guid.Empty)
                {
                    _ = _mainViewModel.OpenReportAsync(openReportId);
                }
            }

            desktop.Exit += OnDesktopExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnMainAppReportReady(ReportNotice notice)
    {
        if (_daemonClient is null || _localization is null || _reportLoader is null || _sessionLoader is null)
            return;

        if (!(_daemonClient.LatestConfig?.AutoOpenReportOnExit ?? true))
            return;

        ShowInProcessPostGamePopup(notice.ReportId, notice.ReportPath);
    }

    private void ShowInProcessPostGamePopup(Guid reportId, string? knownPath)
    {
        if (_localization is null || _daemonClient is null || _reportLoader is null || _sessionLoader is null)
            return;

        CloseActivePopup();

        PostGamePopupWindow? popup = null;
        var vm = new PostGamePopupViewModel(
            _localization,
            _daemonClient,
            _reportLoader,
            _sessionLoader,
            onViewFullReport: id =>
            {
                CloseActivePopup();
                if (_mainWindow is not null)
                    RestoreAndBringToFront(_mainWindow);
                if (_mainViewModel is not null)
                    _ = _mainViewModel.OpenReportAsync(id);
            },
            onCloseRequested: CloseActivePopup);

        popup = new PostGamePopupWindow
        {
            DataContext = vm
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activePopupWindow, popup))
            {
                _activePopupWindow = null;
                _popupViewModel?.Dispose();
                _popupViewModel = null;
            }
        };

        _popupViewModel = vm;
        _activePopupWindow = popup;
        popup.Show();
        _ = vm.LoadReportAsync(reportId, knownPath);
    }

    private void CloseActivePopup()
    {
        if (_activePopupWindow is { } popup)
        {
            _activePopupWindow = null;
            try { popup.Close(); }
            catch { }
        }
        _popupViewModel?.Dispose();
        _popupViewModel = null;
    }

    private static void LaunchMainUiForReport(Guid reportId)
    {
        string? selfExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfExe) ||
            !Path.GetFileNameWithoutExtension(selfExe).Contains("OpenPerf.UI", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var start = new ProcessStartInfo(selfExe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(selfExe) ?? AppContext.BaseDirectory
            };
            start.ArgumentList.Add("--open-report");
            start.ArgumentList.Add(reportId.ToString("D"));
            using Process? process = Process.Start(start);
        }
        catch { }
    }

    private static void RestoreAndBringToFront(Window window)
    {
        if (!window.IsVisible)
            window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;

        window.Activate();
        if (window.TryGetPlatformHandle() is { } handle)
            DaemonLauncherService.BringWindowToFront(handle.Handle);
    }

    private static bool TryGetFlagValue(string[]? args, string flagName, out string? value)
    {
        value = null;
        if (args is null || args.Length == 0)
            return false;

        string prefix = flagName + "=";
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals(flagName, StringComparison.OrdinalIgnoreCase))
            {
                value = i + 1 < args.Length ? args[i + 1] : string.Empty;
                return true;
            }
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg[prefix.Length..];
                return true;
            }
        }
        return false;
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (sender is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Exit -= OnDesktopExit;
        CloseActivePopup();
        if (_daemonClient is not null)
            _daemonClient.ReportReadyReceived -= OnMainAppReportReady;
        _uiControlHost?.Dispose();
        _uiControlHost = null;
        _mainViewModel?.Dispose();
        _mainViewModel = null;
        _mainWindow = null;
        _popupViewModel?.Dispose();
        _popupViewModel = null;
        _daemonClient?.Dispose();
        _daemonClient = null;
    }
}
