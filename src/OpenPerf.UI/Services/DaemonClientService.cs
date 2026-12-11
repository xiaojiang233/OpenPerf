using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Threading;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;

namespace OpenPerf.UI.Services;

public readonly record struct IpcCommandResult(bool Ok, string? ErrorMessage, IpcResponse? Response);

/// <summary>Transparently manages silent OpenPerf.Daemon connection, hardware specs/telemetry sync, and commands without exposing IPC internals.</summary>
public sealed class DaemonClientService : IDisposable
{
    private static readonly TimeSpan ConnectedPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReconnectPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly LocalizationManager _localization;
    private readonly ConfigPersistenceService _configService;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly Task? _pollTask;
    private readonly Task? _reportWatchTask;

    private DaemonStatus? _latestStatus;
    private MonitorConfig? _latestConfig;
    private SystemHardwareSpecs? _latestHardwareSpecs;
    private bool _configSyncedForConnection;
    private bool _specsRequestedForConnection;
    private bool _uiActive;
    private long _lastReportSequence;
    private int _sensorMask = (int)SensorSubscriptionMask.All;
    private int _disposed;

    public DaemonClientService(LocalizationManager localization, ConfigPersistenceService configService, bool startBackgroundLoops = true)
    {
        _localization = localization;
        _configService = configService;
        _lifetime = _lifetimeCts.Token;
        _latestConfig = _configService.LoadLocalOrDefault();
        if (!string.IsNullOrWhiteSpace(_latestConfig.Locale))
            _localization.SetLocale(_latestConfig.Locale);

        if (startBackgroundLoops)
        {
            DaemonLauncherService.EnsureDaemonRunning();
            _pollTask = Task.Run(() => PollLoopAsync(_lifetime));
            _reportWatchTask = Task.Run(() => WatchReportsLoopAsync(_lifetime));
        }
    }

    public event Action? StateUpdated;
    public event Action<ReportNotice>? ReportReadyReceived;

    public DaemonStatus? LatestStatus => _latestStatus;
    public MonitorConfig? LatestConfig => _latestConfig;
    public SystemHardwareSpecs? LatestHardwareSpecs => _latestHardwareSpecs;
    public PawnIoStatus PawnIoStatus => _latestStatus?.PawnIoStatus ?? PawnIoStatus.UnsupportedPlatform;

    public SensorSubscriptionMask ActiveSensorMask
    {
        get => (SensorSubscriptionMask)Volatile.Read(ref _sensorMask);
        set => Volatile.Write(ref _sensorMask, (int)value);
    }

    public void SetUiActive(bool active)
    {
        Volatile.Write(ref _uiActive, active);
        TriggerImmediatePoll();
    }

    public void NotifyUiClosing()
    {
        Volatile.Write(ref _uiActive, false);
        try
        {
            using var cts = new CancellationTokenSource(200);
            _ = IpcEndpoint.SendAsync(new IpcRequest(IpcCommands.Status, UiActive: false), cts.Token).GetAwaiter().GetResult();
        }
        catch { }
    }

    public void TriggerImmediatePoll()
    {
        if (!_lifetime.IsCancellationRequested && _wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); }
            catch (Exception error) when (error is SemaphoreFullException or ObjectDisposedException) { }
        }
    }

    public async Task<IpcCommandResult> RefreshConfigAsync(CancellationToken cancellationToken = default)
    {
        IpcCommandResult result = await SendSafeAsync(new IpcRequest(IpcCommands.GetConfig), cancellationToken).ConfigureAwait(false);
        if (result.Ok && result.Response is { } reply)
        {
            if (reply.Config is { } cfg)
            {
                _latestConfig = cfg;
                SaveConfigSilently(cfg);
            }
            if (!string.IsNullOrWhiteSpace(reply.Locale))
                _localization.SetLocale(reply.Locale);
            RaiseStateUpdated();
        }
        return result;
    }

    public async Task<IpcCommandResult> SetConfigAsync(MonitorConfig config, CancellationToken cancellationToken = default)
    {
        SaveConfigSilently(config);
        _latestConfig = config;
        IpcCommandResult result = await SendSafeAsync(new IpcRequest(IpcCommands.SetConfig, Config: config), cancellationToken)
            .ConfigureAwait(false);
        if (result.Ok && result.Response is { } reply)
        {
            if (reply.Config is { } cfg)
            {
                _latestConfig = cfg;
                SaveConfigSilently(cfg);
            }
            if (!string.IsNullOrWhiteSpace(reply.Locale))
                _localization.SetLocale(reply.Locale);
            TriggerImmediatePoll();
        }
        return result;
    }

    public async Task<IpcCommandResult> SetOverlayAsync(bool visible, CancellationToken cancellationToken = default)
    {
        IpcCommandResult result = await SendSafeAsync(new IpcRequest(IpcCommands.SetOverlay, Visible: visible), cancellationToken)
            .ConfigureAwait(false);
        if (result.Ok && _latestConfig is { } cfg)
        {
            MonitorConfig updated = cfg with { EnableOverlay = visible };
            _latestConfig = updated;
            SaveConfigSilently(updated);
            TriggerImmediatePoll();
        }
        return result;
    }

    public async Task<IpcCommandResult> SetLocaleAsync(string locale, CancellationToken cancellationToken = default)
    {
        IpcCommandResult result = await SendSafeAsync(new IpcRequest(IpcCommands.SetLocale, Locale: locale), cancellationToken)
            .ConfigureAwait(false);
        if (result.Ok && result.Response is { } reply)
        {
            if (reply.Config is { } cfg)
            {
                _latestConfig = cfg;
                SaveConfigSilently(cfg);
            }
            if (!string.IsNullOrWhiteSpace(reply.Locale))
                _localization.SetLocale(reply.Locale);
            TriggerImmediatePoll();
        }
        return result;
    }

    public async Task<IpcCommandResult> ReloadPawnIoAsync(bool enable = true, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        IpcCommandResult result = await SendSafeAsync(
            new IpcRequest(IpcCommands.ReloadPawnIo, EnablePawnIo: enable), timeout.Token).ConfigureAwait(false);
        if (result.Ok && result.Response is { } reply)
        {
            if (reply.Config is { } cfg)
            {
                _latestConfig = cfg;
                SaveConfigSilently(cfg);
            }
            if (reply.Status is { } status)
                _latestStatus = status;
            RaiseStateUpdated();
        }
        return result;
    }

    public Task<IpcCommandResult> ListReportsAsync(int offset = 0, CancellationToken cancellationToken = default) =>
        SendSafeAsync(new IpcRequest(IpcCommands.ListReports, ReportOffset: offset), cancellationToken);

    public Task<IpcCommandResult> GetReportAsync(Guid reportId, CancellationToken cancellationToken = default) =>
        SendSafeAsync(new IpcRequest(IpcCommands.GetReport, ReportId: reportId), cancellationToken);

    public Task<IpcCommandResult> DeleteReportAsync(Guid reportId, CancellationToken cancellationToken = default) =>
        SendSafeAsync(new IpcRequest(IpcCommands.DeleteReport, ReportId: reportId), cancellationToken);

    public Task<IpcCommandResult> GetProcessFilterAsync(CancellationToken cancellationToken = default) =>
        SendSafeAsync(new IpcRequest(IpcCommands.GetProcessFilter), cancellationToken);

    public async Task<IpcCommandResult> SetProcessFilterAsync(ProcessFilterConfig filter, CancellationToken cancellationToken = default)
    {
        IpcCommandResult result = await SendSafeAsync(
            new IpcRequest(IpcCommands.SetProcessFilter, ProcessFilter: filter), cancellationToken).ConfigureAwait(false);
        if (result.Ok && result.Response?.ProcessFilter is { } synced && _latestConfig is { } cfg)
        {
            MonitorConfig updated = cfg with { ProcessFilter = synced };
            _latestConfig = updated;
            SaveConfigSilently(updated);
        }
        return result;
    }

    public string LocalizeError(IpcError? error)
    {
        if (error is null)
            return string.Empty;

        string key = "error." + error.Code;
        string translated = _localization.T(key);
        return translated != key ? translated : error.Message;
    }

    private void SaveConfigSilently(MonitorConfig config)
    {
        try { _configService.Save(config); }
        catch { }
    }

    private async Task<IpcCommandResult> SendSafeAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
            IpcResponse response = await IpcEndpoint.SendAsync(request, linked.Token).ConfigureAwait(false);
            if (!response.Ok)
                return new IpcCommandResult(false, LocalizeError(response.Error), response);

            return new IpcCommandResult(true, null, response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            return new IpcCommandResult(false, null, null);
        }
        catch (Exception error) when (error is IOException or SocketException or TimeoutException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            return new IpcCommandResult(false, null, null);
        }
    }

    private async Task PollLoopAsync(CancellationToken stop)
    {
        int missedTicks = 0;
        while (!stop.IsCancellationRequested)
        {
            bool connected = false;
            try
            {
                IpcResponse response = await IpcEndpoint.SendAsync(
                    new IpcRequest(
                        IpcCommands.Status,
                        SensorMask: ActiveSensorMask,
                        UiActive: Volatile.Read(ref _uiActive)),
                    stop).ConfigureAwait(false);

                if (response is { Ok: true, Status: { } status })
                {
                    connected = true;
                    missedTicks = 0;
                    _latestStatus = status;

                    if (!string.IsNullOrWhiteSpace(status.Locale) &&
                        !string.Equals(status.Locale, _localization.CurrentLocale, StringComparison.OrdinalIgnoreCase))
                    {
                        _localization.SetLocale(status.Locale);
                    }

                    if (!_configSyncedForConnection)
                    {
                        await SyncConfigOnConnectAsync(stop).ConfigureAwait(false);
                        _configSyncedForConnection = true;
                    }

                    if (!_specsRequestedForConnection)
                    {
                        IpcResponse specReply = await IpcEndpoint.SendAsync(
                            new IpcRequest(IpcCommands.GetHardwareSpecs), stop).ConfigureAwait(false);
                        if (specReply is { Ok: true, HardwareSpecs: { } specs })
                        {
                            _latestHardwareSpecs = specs;
                            _specsRequestedForConnection = true;
                        }
                    }

                    RaiseStateUpdated();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException or JsonException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (connected)
                    RaiseStateUpdated(); // The status arrived even if a follow-up request failed.
            }

            if (!connected)
            {
                _configSyncedForConnection = false;
                _specsRequestedForConnection = false;
                _lastReportSequence = 0;
                if (_latestStatus is not null)
                {
                    _latestStatus = null;
                    RaiseStateUpdated();
                }
                missedTicks++;
                if (missedTicks >= 4)
                {
                    missedTicks = 0;
                    DaemonLauncherService.EnsureDaemonRunning();
                }
            }

            TimeSpan delay = connected ? ConnectedPollInterval : ReconnectPollInterval;
            try
            {
                await _wakeSignal.WaitAsync(delay, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task SyncConfigOnConnectAsync(CancellationToken stop)
    {
        IpcResponse cfgReply = await IpcEndpoint.SendAsync(new IpcRequest(IpcCommands.GetConfig), stop)
            .ConfigureAwait(false);
        if (cfgReply is { Ok: true, Config: { } cfg })
        {
            string? selfExe = Environment.ProcessPath;
            bool isUiBinary = !string.IsNullOrWhiteSpace(selfExe) &&
                Path.GetFileNameWithoutExtension(selfExe).Contains("OpenPerf.UI", StringComparison.OrdinalIgnoreCase);
            if (isUiBinary &&
                !string.Equals(cfg.ReportUiExecutablePath, selfExe, StringComparison.OrdinalIgnoreCase))
            {
                MonitorConfig registered = cfg with { ReportUiExecutablePath = selfExe };
                IpcResponse setReply = await IpcEndpoint.SendAsync(
                    new IpcRequest(IpcCommands.SetConfig, Config: registered), stop).ConfigureAwait(false);
                if (setReply is { Ok: true, Config: { } synced })
                    cfg = synced;
            }

            _latestConfig = cfg;
            SaveConfigSilently(cfg);
            if (!string.IsNullOrWhiteSpace(cfgReply.Locale))
                _localization.SetLocale(cfgReply.Locale);
        }
    }

    private async Task WatchReportsLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (_latestStatus is null)
            {
                try { await Task.Delay(500, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                waitCts.CancelAfter(TimeSpan.FromSeconds(25));
                long cursor = Volatile.Read(ref _lastReportSequence);
                IpcResponse reply = await IpcEndpoint.SendAsync(
                    new IpcRequest(IpcCommands.WaitForReport, AfterEventSequence: cursor), waitCts.Token).ConfigureAwait(false);

                if (reply is { Ok: true, Event: "report_ready", ReportReady: { } notice })
                {
                    Volatile.Write(ref _lastReportSequence, notice.Sequence);
                    Dispatcher.UIThread.Post(() => ReportReadyReceived?.Invoke(notice));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or TimeoutException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                try { await Task.Delay(800, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void RaiseStateUpdated() => Dispatcher.UIThread.Post(() => StateUpdated?.Invoke());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _lifetimeCts.Cancel();
        _ = DisposeAfterPollingAsync();
    }

    private async Task DisposeAfterPollingAsync()
    {
        try
        {
            await Task.WhenAll(_pollTask ?? Task.CompletedTask, _reportWatchTask ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
        }
        finally
        {
            _wakeSignal.Dispose();
            _lifetimeCts.Dispose();
        }
    }
}
