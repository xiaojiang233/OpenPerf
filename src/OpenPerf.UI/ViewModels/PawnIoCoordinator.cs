using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenPerf.Core.Localization;
using OpenPerf.Core.Models;
using OpenPerf.UI.Services;

namespace OpenPerf.UI.ViewModels;

/// <summary>Shared reactive coordinator for PawnIO driver status detection, download progress, elevated install, and live Daemon reload.</summary>
public sealed partial class PawnIoCoordinator : ObservableObject, IDisposable
{
    private readonly LocalizationManager _loc;
    private readonly DaemonClientService _daemon;
    private readonly PawnIoInstallerService _installer = new();
    private bool _bannerDismissed;
    private CancellationTokenSource? _installCts;

    public PawnIoCoordinator(LocalizationManager loc, DaemonClientService daemon)
    {
        _loc = loc;
        _daemon = daemon;
        _loc.LocaleChanged += OnLocaleChanged;
        _daemon.StateUpdated += RefreshStatus;
        RefreshStatus();
    }

    public LocalizationManager Loc => _loc;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMissingBanner))]
    [NotifyPropertyChangedFor(nameof(CanInstallDriver))]
    [NotifyPropertyChangedFor(nameof(IsSupportedPlatform))]
    [NotifyPropertyChangedFor(nameof(IsInstalled))]
    private PawnIoStatus _status = OperatingSystem.IsWindows() ? PawnIoStatus.NotInstalled : PawnIoStatus.UnsupportedPlatform;

    [ObservableProperty]
    private string _statusDisplayText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMissingBanner))]
    [NotifyPropertyChangedFor(nameof(CanInstallDriver))]
    private bool _isInstalling;

    [ObservableProperty]
    private double _installProgressPercent;

    [ObservableProperty]
    private string _installStageText = string.Empty;

    [ObservableProperty]
    private string _feedbackMessage = string.Empty;

    [ObservableProperty]
    private bool _isFeedbackError;

    public bool IsSupportedPlatform => Status != PawnIoStatus.UnsupportedPlatform;
    public bool IsInstalled => Status is PawnIoStatus.Active or PawnIoStatus.InstalledDisabled;
    public bool CanInstallDriver => !IsInstalling && Status == PawnIoStatus.NotInstalled;
    public bool ShowMissingBanner => OperatingSystem.IsWindows() && (Status == PawnIoStatus.NotInstalled || IsInstalling) && !_bannerDismissed;

    public void RefreshStatus()
    {
        Status = _daemon.LatestStatus?.PawnIoStatus
            ?? (OperatingSystem.IsWindows() ? PawnIoStatus.NotInstalled : PawnIoStatus.UnsupportedPlatform);
        UpdateStatusText();
    }

    private void UpdateStatusText()
    {
        StatusDisplayText = Status switch
        {
            PawnIoStatus.Active => _loc.T("ui.pawnio.status_active"),
            PawnIoStatus.InstalledDisabled => _loc.T("ui.pawnio.status_disabled"),
            PawnIoStatus.NotInstalled => _loc.T("ui.pawnio.status_not_installed"),
            _ => _loc.T("ui.pawnio.status_unsupported")
        };
    }

    private void OnLocaleChanged(LocalizationSnapshot _) => UpdateStatusText();

    [RelayCommand]
    private void DismissBanner()
    {
        _bannerDismissed = true;
        OnPropertyChanged(nameof(ShowMissingBanner));
    }

    [RelayCommand]
    private async Task InstallDriverAsync()
    {
        if (IsInstalling)
            return;

        _bannerDismissed = false;
        IsInstalling = true;
        InstallProgressPercent = 0;
        FeedbackMessage = string.Empty;
        IsFeedbackError = false;
        InstallStageText = string.Format(CultureInfo.InvariantCulture, _loc.T("ui.pawnio.downloading"), 0);
        OnPropertyChanged(nameof(ShowMissingBanner));

        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<PawnIoInstallProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    InstallProgressPercent = p.Percent;
                    InstallStageText = p.Stage switch
                    {
                        PawnIoInstallStage.Downloading => string.Format(CultureInfo.InvariantCulture, _loc.T("ui.pawnio.downloading"), p.Percent),
                        PawnIoInstallStage.Installing => _loc.T("ui.pawnio.installing"),
                        PawnIoInstallStage.Reloading => _loc.T("ui.pawnio.reloading"),
                        _ => string.Empty
                    };
                });
            });

            (bool ok, PawnIoStatus finalStatus, string? error) =
                await _installer.InstallAndActivateAsync(_daemon, progress, _installCts.Token);

            Status = finalStatus;
            UpdateStatusText();
            if (ok)
            {
                IsFeedbackError = false;
                FeedbackMessage = _loc.T("ui.pawnio.install_success");
            }
            else
            {
                IsFeedbackError = true;
                FeedbackMessage = !string.IsNullOrWhiteSpace(error)
                    ? string.Format(CultureInfo.InvariantCulture, _loc.T("ui.pawnio.install_failed"), error)
                    : _loc.T("ui.pawnio.install_cancelled");
            }
        }
        finally
        {
            IsInstalling = false;
            InstallStageText = string.Empty;
            OnPropertyChanged(nameof(ShowMissingBanner));
        }
    }

    public void Dispose()
    {
        _loc.LocaleChanged -= OnLocaleChanged;
        _daemon.StateUpdated -= RefreshStatus;
        _installCts?.Cancel();
        _installCts?.Dispose();
    }
}
