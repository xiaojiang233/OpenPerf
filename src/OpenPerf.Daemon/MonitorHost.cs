using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Localization;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Daemon.AutoSession;

namespace OpenPerf.Daemon;

internal sealed partial class MonitorHost : IDisposable
{
    private readonly LocalizationService _localization;
    private readonly CancellationTokenSource _stopping;
    private readonly DoubleBufferedSnapshot<ExtendedTelemetrySnapshot> _sensors = new(ExtendedTelemetrySnapshot.CreateUnavailable());
    private readonly long[] _subscriptionExpiry = new long[13];
    private int _recordingSensors;
    private readonly DoubleBufferedSnapshot<OverlaySnapshot> _live = new(new OverlaySnapshot { Metrics = LiveMetrics.Empty });
    private readonly ConcurrentQueue<RecordingCommand> _commands = new();
    private readonly Lock _localeLock = new();
    private readonly Lock _configSaveLock = new();
    private readonly ManualResetEventSlim _sensorsReady = new(false);
    private readonly string _configPath;
    private MonitorConfig _config;
    private ISystemHardwareProvider? _hardwareProvider;
    private SystemHardwareSpecs? _hardwareSpecs;
    private RecordingState _recording = new(null, false, null, false);
    private bool _overlayVisible = false, _overlayAvailable = false;
    private uint _trackedGamePid = 0;
    private int _shutdownRequested;
    private Thread? _sensorThread, _frameThread;
    private Exception? _failure;

    public MonitorHost(MonitorConfig config, LocalizationService localization, CancellationTokenSource stopping, string? configPath = null)
    {
        _config = config;
        _localization = localization;
        _stopping = stopping;
        _configPath = configPath ?? IpcEndpoint.ConfigFilePath;
    }

    public Exception? Failure => Volatile.Read(ref _failure);

    public void Start()
    {
        _sensorThread = StartWorker("OpenPerf sensors", RunSensors, ThreadPriority.BelowNormal);
        _frameThread = StartWorker("OpenPerf frames", RunFrames);
        StartAutoSessions();
        StartOverlay();
        StartTray();
    }

    partial void StartOverlay();
    partial void JoinOverlay();
    partial void StartTray();
    partial void StopTray();
    partial void NotifyTrayMetadataChanged();
    partial void SyncPreferredFrameTarget(IFrameCollector collector);

    private Thread StartWorker(string name, Action run, ThreadPriority priority = ThreadPriority.Normal)
    {
        var thread = new Thread(() =>
        {
            try
            {
                run();
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref _failure, error, null);
                _stopping.Cancel();
            }
        }) { Name = name, Priority = priority, IsBackground = true };
        thread.Start();
        return thread;
    }

    public IpcResponse Error(string code)
    {
        LocalizationSnapshot language = _localization.Current;
        return IpcResponse.Failure(code, language.T("error." + code)) with { Locale = language.Locale };
    }

    public async Task<IpcResponse> DispatchAsync(IpcRequest request, CancellationToken stop)
    {
        if (request.ProtocolVersion != IpcCommands.Version)
            return Error("unsupported_protocol");

        switch (request.Command)
        {
            case IpcCommands.Sensors:
                request = request with { SensorMask = SensorSubscriptionMask.All };
                RenewSubscriptions(SensorSubscriptionMask.All);
                await Task.Delay(2200, stop).ConfigureAwait(false);
                goto case IpcCommands.Status;
            case IpcCommands.Status:
                if (request.UiActive is { } uiActive) _reportEvents.MarkUiActive(uiActive);
                if ((request.SensorMask.GetValueOrDefault() & ~SensorSubscriptionMask.All) != 0)
                    return Error("invalid_request");
                RenewSubscriptions(request.SensorMask ?? SensorSubscriptionMask.Basic);
                HardwareStatus? hardware = request.SensorMask is not null ? ReadHardwareStatus() : null;
                return Success("cli.status") with { Status = BuildStatus(hardware) };
            case IpcCommands.GetHardwareSpecs:
                SystemHardwareSpecs? specs = ReadHardwareSpecs();
                return specs is null
                    ? Error("hardware_unavailable")
                    : new IpcResponse(true, HardwareSpecs: specs);
            case IpcCommands.ReloadPawnIo:
                bool enablePawnIo = request.EnablePawnIo ?? true;
                MonitorConfig pawnCfg;
                lock (_localeLock)
                {
                    pawnCfg = _config with
                    {
                        EnablePawnIoHardwareSensors = enablePawnIo,
                        EnablePawnIoCpuTemp = enablePawnIo
                    };
                    Volatile.Write(ref _config, pawnCfg);
                    SaveConfigBestEffort(pawnCfg);
                }
                if (enablePawnIo)
                    RenewSubscriptions(SensorSubscriptionMask.CpuTemperature | SensorSubscriptionMask.MotherboardFans);
                long reload = Interlocked.Increment(ref _pawnIoReloadRequested);
                if (enablePawnIo)
                {
                    for (int wait = 0; wait < 12 && Volatile.Read(ref _pawnIoReloadCompleted) < reload; wait++)
                        await Task.Delay(50, stop).ConfigureAwait(false);
                }
                return Success("cli.config_updated") with
                {
                    Config = pawnCfg,
                    Status = BuildStatus(ReadHardwareStatus())
                };
            case IpcCommands.Shutdown:
                if (Interlocked.Exchange(ref _shutdownRequested, 1) == 0)
                    _stopping.CancelAfter(60);
                return new IpcResponse(true);
            case IpcCommands.GetConfig:
                lock (_localeLock)
                    return Success("cli.config_received") with { Config = _config };
            case IpcCommands.GetProcessFilter:
                lock (_localeLock)
                    return new IpcResponse(true, ProcessFilter: _config.ProcessFilter ?? ProcessFilterConfig.CreateDefault());
            case IpcCommands.SetProcessFilter:
                if (request.ProcessFilter is not { } filter)
                    return Error("invalid_request");
                try { filter.Validate(); }
                catch (ArgumentException) { return Error("invalid_config"); }
                lock (_localeLock)
                {
                    MonitorConfig nextFilterCfg = _config with { ProcessFilter = filter };
                    Volatile.Write(ref _config, nextFilterCfg);
                    SaveConfigBestEffort(nextFilterCfg);
                }
                return new IpcResponse(true, ProcessFilter: filter);
            case IpcCommands.TestProcessFilter:
                return TestProcess(request.ProcessId);
            case IpcCommands.ListReports:
            case IpcCommands.GetReport:
            case IpcCommands.DeleteReport:
            case IpcCommands.WaitForReport:
                return await HandleReportRequest(request, stop).ConfigureAwait(false);
            case IpcCommands.SetConfig:
                if (request.Config is null)
                    return Error("invalid_request");
                try
                {
                    request.Config.Validate();
                }
                catch (Exception error) when (error is ArgumentException or ArgumentOutOfRangeException)
                {
                    return Error("invalid_config");
                }

                MonitorConfig updated;
                bool localeUpdated = false;
                lock (_localeLock)
                {
                    string before = _localization.Current.Locale;
                    string resolved = _localization.SetLocale(request.Config.Locale).Locale;
                    localeUpdated = before != resolved;
                    string selection = request.Config.Locale.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : resolved;
                    updated = request.Config with { Locale = selection };
                    Volatile.Write(ref _config, updated);
                    SaveConfigBestEffort(updated);
                }

                if (Volatile.Read(ref _overlayAvailable))
                    Volatile.Write(ref _overlayVisible, updated.EnableOverlay);
                if (localeUpdated)
                    NotifyTrayMetadataChanged();

                return Success("cli.config_updated") with { Config = updated };
            case IpcCommands.SetLocale:
                if (!LocalizationService.IsLocaleSupported(request.Locale))
                    return Error("invalid_locale");
                lock (_localeLock)
                {
                    string resolved = _localization.SetLocale(request.Locale!).Locale;
                    string selection = request.Locale!.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : resolved;
                    _config = _config with { Locale = selection };
                    SaveConfigBestEffort(_config);
                    NotifyTrayMetadataChanged();
                    return Success("cli.locale_changed") with { Config = _config };
                }
            case IpcCommands.SetOverlay:
                if (request.Visible is not bool visible)
                    return Error("invalid_request");
                if (!Volatile.Read(ref _overlayAvailable))
                    return Error("overlay_unavailable");
                Volatile.Write(ref _overlayVisible, visible);
                PersistOverlayVisibility(visible);
                return Success("cli.overlay_updated") with { Visible = visible };
            case IpcCommands.Start:
            case IpcCommands.Stop:
                var completion = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                _commands.Enqueue(new RecordingCommand(request.Command == IpcCommands.Start ? RecordingAction.Start : RecordingAction.Stop,
                    completion));
                return await completion.Task.WaitAsync(stop).ConfigureAwait(false);
            case null:
            case "":
                return Error("invalid_request");
            default:
                return Error("unknown_command");
        }
    }

    private IpcResponse Success(string key)
    {
        LocalizationSnapshot language = _localization.Current;
        return new(true, Locale: language.Locale, Message: language.T(key));
    }

    private int _vendorValue;
    private long _pawnIoReloadRequested, _pawnIoReloadCompleted;

    private DaemonStatus BuildStatus(HardwareStatus? hardware)
    {
        RecordingState state = Volatile.Read(ref _recording);
        MonitorConfig settings = Volatile.Read(ref _config);
        PawnIoStatus pawnIo = Volatile.Read(ref _hardwareProvider)?.GetPawnIoStatus(settings)
            ?? PlatformServices.GetPawnIoStatus(settings);
        return new DaemonStatus(
            _live.Read().Metrics,
            (GpuVendor)Volatile.Read(ref _vendorValue),
            Volatile.Read(ref _overlayVisible),
            Volatile.Read(ref _overlayAvailable),
            state.Id,
            state.Finalizing,
            Stopwatch.Frequency,
            state.LastSummary,
            state.Failed ? new IpcError("recording_failed", _localization.T("error.recording_failed")) : null,
            _localization.Current.Locale,
            hardware,
            pawnIo);
    }

    private SystemHardwareSpecs? ReadHardwareSpecs()
    {
        if (_hardwareSpecs is { } cached)
            return cached;

        SystemHardwareSpecs? specs;
        ISystemHardwareProvider? provider = Volatile.Read(ref _hardwareProvider);
        if (provider is not null)
        {
            ExtendedTelemetrySnapshot current = _sensors.Read();
            specs = provider.ReadHardwareSpecs(in current);
        }
        else
        {
            specs = PlatformServices.CollectHardwareSpecs();
        }

        if (specs is not null)
            Volatile.Write(ref _hardwareSpecs, specs);
        return specs;
    }

    private void PersistOverlayVisibility(bool visible)
    {
        lock (_localeLock)
        {
            if (_config.EnableOverlay == visible)
                return;
            _config = _config with { EnableOverlay = visible };
            SaveConfigBestEffort(_config);
        }
    }

    private void SaveConfigBestEffort(MonitorConfig config)
    {
        lock (_configSaveLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_configPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var indented = new OpenPerfJsonContext(new JsonSerializerOptions(OpenPerfJsonContext.Default.Options)
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                string tmp = _configPath + ".daemon.tmp";
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(config, indented.MonitorConfig));
                File.Move(tmp, _configPath, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
    }

    private static SensorSubscriptionMask OverlaySubscription(OsdSensorMask osd)
    {
        SensorSubscriptionMask mask = SensorSubscriptionMask.None;
        if ((osd & (OsdSensorMask.CpuUtilization | OsdSensorMask.CpuClock)) != 0)
            mask |= SensorSubscriptionMask.CpuLoad;
        if ((osd & OsdSensorMask.CpuTemperature) != 0)
            mask |= SensorSubscriptionMask.CpuTemperature;
        if ((osd & (OsdSensorMask.CpuPower | OsdSensorMask.WallPower | OsdSensorMask.RecordingEnergy)) != 0)
            mask |= SensorSubscriptionMask.CpuPower;
        if ((osd & (OsdSensorMask.GpuUtilization | OsdSensorMask.GpuClock | OsdSensorMask.GpuVram)) != 0)
            mask |= SensorSubscriptionMask.GpuLoad;
        if ((osd & OsdSensorMask.GpuTemperature) != 0)
            mask |= SensorSubscriptionMask.GpuThermals;
        if ((osd & (OsdSensorMask.GpuPower | OsdSensorMask.WallPower | OsdSensorMask.RecordingEnergy)) != 0)
            mask |= SensorSubscriptionMask.GpuLoad | SensorSubscriptionMask.GpuPower;
        if ((osd & OsdSensorMask.RamUsage) != 0)
            mask |= SensorSubscriptionMask.Memory;
        if ((osd & OsdSensorMask.Network) != 0)
            mask |= SensorSubscriptionMask.Network;
        if ((osd & (OsdSensorMask.Battery | OsdSensorMask.WallPower | OsdSensorMask.RecordingEnergy)) != 0)
            mask |= SensorSubscriptionMask.Battery;
        return mask;
    }

    private HardwareStatus ReadHardwareStatus()
    {
        using var lease = _sensors.Acquire();
        return HardwareStatus.From(in lease.Value);
    }

    private void RenewSubscriptions(SensorSubscriptionMask groups)
    {
        long until = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
        for (int i = 0; i < _subscriptionExpiry.Length; i++)
        {
            if (((uint)groups & (1u << i)) != 0)
                Interlocked.Exchange(ref _subscriptionExpiry[i], until);
        }
    }

    private void RunSensors()
    {
        MonitorConfig settings = Volatile.Read(ref _config);
        using IGpuSensorProvider gpu = PlatformServices.CreateGpu();
        using ISystemHardwareProvider? hardware = PlatformServices.CreateSystemHardware();
        ISystemPowerProvider power = PlatformServices.CreatePower(settings);
        Volatile.Write(ref _hardwareProvider, hardware);
        _sensorsReady.Set();
        var scheduler = new SensorScheduler();
        ExtendedTelemetrySnapshot snapshot = ExtendedTelemetrySnapshot.CreateUnavailable();
        SensorSubscriptionMask previousSubscriptions = 0;
        string? activeCounterPath = settings.CpuPackagePowerCounterPath;
        Volatile.Write(ref _vendorValue, (int)gpu.Vendor);

        try
        {
            WaitHandle stop = _stopping.Token.WaitHandle;
            while (!_stopping.IsCancellationRequested)
            {
                long reload = Volatile.Read(ref _pawnIoReloadRequested);
                bool forceRefresh = reload != _pawnIoReloadCompleted;
                settings = Volatile.Read(ref _config);
                if (forceRefresh)
                    hardware?.ReloadPawnIo();
                hardware?.Configure(settings);
                if (!string.Equals(activeCounterPath, settings.CpuPackagePowerCounterPath, StringComparison.Ordinal))
                {
                    ISystemPowerProvider previousPower = power;
                    power = PlatformServices.CreatePower(settings);
                    previousPower.Dispose();
                    activeCounterPath = settings.CpuPackagePowerCounterPath;
                }

                long now = Stopwatch.GetTimestamp();
                var subscribed = (SensorSubscriptionMask)Volatile.Read(ref _recordingSensors);
                if (Volatile.Read(ref _overlayVisible))
                    subscribed |= OverlaySubscription(settings.OsdSensors);
                for (int i = 0; i < _subscriptionExpiry.Length; i++)
                {
                    if (Volatile.Read(ref _subscriptionExpiry[i]) > now)
                        subscribed |= (SensorSubscriptionMask)(1u << i);
                }
                if (settings.EnableGpuPowerPolling)
                {
                    if ((subscribed & SensorSubscriptionMask.GpuLoad) != 0)
                        subscribed |= SensorSubscriptionMask.GpuPower;
                }
                else
                    subscribed &= ~SensorSubscriptionMask.GpuPower;
                if (!settings.EnablePawnIoHardwareSensors)
                    subscribed &= ~SensorSubscriptionMask.MotherboardFans;

                SensorSubscriptionMask due = scheduler.Select(now, settings.SensorIntervalMs, subscribed);
                if (forceRefresh)
                    due |= subscribed & (SensorSubscriptionMask.CpuTemperature | SensorSubscriptionMask.MotherboardFans);
                if (due != 0 || previousSubscriptions != subscribed)
                {
                    TelemetryAggregator.Clear(ref snapshot, previousSubscriptions & ~subscribed);
                    previousSubscriptions = subscribed;
                    snapshot.TimestampTicks = now;
                    snapshot.FreshGroups = due;
                    if ((due & SensorScheduler.Fast) != 0) snapshot.FastTicks = now;
                    if ((due & SensorScheduler.Normal) != 0) snapshot.NormalTicks = now;
                    if ((due & SensorScheduler.Heavy) != 0) snapshot.HeavyTicks = now;

                    SensorSubscriptionMask powerGroups = due & (SensorSubscriptionMask.CpuPower | SensorSubscriptionMask.Battery);
                    if (powerGroups != 0)
                    {
                        SystemPowerReading system = power.Read(powerGroups);
                        if ((powerGroups & SensorSubscriptionMask.CpuPower) != 0)
                            snapshot.CpuPackageWatts = system.CpuPackageWatts;
                        if ((powerGroups & SensorSubscriptionMask.Battery) != 0)
                        {
                            snapshot.BatterySupply = system.BatterySupply;
                            snapshot.BatteryNetWatts = system.BatteryNetWatts;
                            snapshot.BatteryPercent = system.BatteryPercent;
                        }
                    }

                    uint preferredPid = settings.TargetProcessId != 0 ? settings.TargetProcessId : Volatile.Read(ref _trackedGamePid);
                    const SensorSubscriptionMask GpuGroups =
                        SensorSubscriptionMask.GpuLoad | SensorSubscriptionMask.GpuThermals | SensorSubscriptionMask.GpuPower;
                    if ((due & GpuGroups) != 0)
                    {
                        snapshot.GpuCount = gpu.ReadAdapters(snapshot.Gpus, due, preferredPid, out snapshot.PrimaryGpuIndex);
                        TelemetryAggregator.Clear(ref snapshot, GpuGroups & ~subscribed);
                        Volatile.Write(ref _vendorValue, (int)gpu.Vendor);
                    }

                    hardware?.Read(ref snapshot, due, preferredPid, settings);
                    _sensors.Publish(snapshot);
                }
                if (forceRefresh)
                    Volatile.Write(ref _pawnIoReloadCompleted, reload);
                if (stop.WaitOne(50))
                    break;
            }
        }
        finally
        {
            Volatile.Write(ref _hardwareProvider, null);
            power.Dispose();
        }
    }

    private void RunFrames()
    {
        MonitorConfig settings = Volatile.Read(ref _config);
        IFrameCollector collector = PlatformServices.CreateFrames(settings);
        bool activeSimulated = settings.ForceSimulatedFrames;
        uint activeTargetPid = settings.TargetProcessId;
        var batch = new FrameSample[256];
        var history = new LiveFrameHistory();
        var capture = new CaptureSession(this);
        long nextRefresh = 0;
        WaitHandle stop = _stopping.Token.WaitHandle;
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                settings = Volatile.Read(ref _config);
                if (settings.ForceSimulatedFrames != activeSimulated || settings.TargetProcessId != activeTargetPid)
                {
                    collector.Dispose();
                    collector = PlatformServices.CreateFrames(settings);
                    activeSimulated = settings.ForceSimulatedFrames;
                    activeTargetPid = settings.TargetProcessId;
                }

                SyncPreferredFrameTarget(collector);
                int count = collector.Collect(batch);
                uint lastPresentPid = 0;
                for (int i = 0; i < count; i++)
                {
                    FrameSample frame = batch[i];
                    if (!frame.IsValid)
                        continue;

                    history.Add(frame);
                    capture.Append(frame);
                    if (frame.Source != FrameSource.Simulated && frame.ProcessId != 0)
                        lastPresentPid = frame.ProcessId;
                }
                if (lastPresentPid != 0)
                    _presentActivity.Publish(new FrameActivity(lastPresentPid, Stopwatch.GetTimestamp()));

                SystemTelemetrySnapshot sensors;
                OsdHardwareSnapshot osdHardware;
                SystemPowerReadingEstimate systemPower;
                using (var lease = _sensors.Acquire())
                {
                    ref readonly ExtendedTelemetrySnapshot hardware = ref lease.Value;
                    sensors = hardware.ToLegacy();
                    osdHardware = OsdHardwareSnapshot.From(in hardware);
                    systemPower = SystemPowerEstimator.Estimate(in hardware, settings);
                    capture.AddTelemetry(sensors, in hardware);
                }
                capture.CheckWriter();
                while (_commands.TryDequeue(out RecordingCommand command))
                    capture.HandleCommand(command);

                long refreshInterval = Stopwatch.Frequency * Math.Min(settings.OverlayRefreshIntervalMs, 500) / 1000L;
                long now = Stopwatch.GetTimestamp();
                if (now >= nextRefresh)
                {
                    nextRefresh = now + refreshInterval;
                    OverlaySnapshot snapshot = default;
                    FrameStatistics stats = history.Read(now, collector.Source, ref snapshot);
                    snapshot.Metrics = new(collector.Source, stats, sensors, capture.Energy, capture.IsRecording,
                        systemPower, capture.SystemEnergy, osdHardware);
                    _live.Publish(snapshot);
                }

                if (stop.WaitOne(settings.FramePollIntervalMs))
                    break;
            }
        }
        finally
        {
            try { collector.Dispose(); }
            finally { capture.FinishOnShutdown(); }
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        StopTray();
        _frameThread?.Join();
        _sensorThread?.Join();
        _autoSessionThread?.Join();
        JoinOverlay();
        _sensorsReady.Dispose();
    }

    private enum RecordingAction { Start, Stop, Toggle, AutoStart, AutoStop }
    private readonly record struct RecordingCommand(RecordingAction Action, TaskCompletionSource<IpcResponse>? Reply = null,
        GameSessionContext? Game = null, Guid? AutoSessionId = null);
    private sealed record RecordingState(Guid? Id, bool Finalizing, SessionSummary? LastSummary, bool Failed,
        bool Automatic = false, OpenPerf.Core.Reporting.GameIdentity? Game = null);

    private sealed class CaptureSession(MonitorHost owner)
    {
        private RecordingWriter? _writer;
        private EnergyIntegrator? _energy;
        private SystemEnergyIntegrator? _systemEnergy;
        private MonitorConfig? _sessionConfig;
        private double _firstEmiJoules, _lastEmiJoules;
        private long _lastPowerTicks;
        private bool _automatic;
        private GameSessionContext? _game;
        private long _lastSensorTicks;
        private TaskCompletionSource<IpcResponse>? _startReply, _stopReply;
        private SessionSummary? _lastSummary;
        private bool _finalizing;

        public bool IsRecording => _writer is not null && !_finalizing;
        public SessionEnergy Energy => IsRecording ? _energy!.GetStatistics() : SessionEnergy.Empty;
        public SystemConsumption? SystemEnergy => IsRecording ? _systemEnergy!.GetStatistics() : null;

        public void Append(in FrameSample frame)
        {
            if (IsRecording && frame.TimestampTicks >= _writer!.StartTicks &&
                (!_automatic || frame.ProcessId == _game?.Game.Process.Pid))
                _writer.Append(frame);
        }

        public void AddTelemetry(in SystemTelemetrySnapshot telemetry, in ExtendedTelemetrySnapshot hardware)
        {
            if (!IsRecording || telemetry.TimestampTicks <= _lastSensorTicks || telemetry.TimestampTicks < _writer!.StartTicks)
                return;

            _lastSensorTicks = telemetry.TimestampTicks;
            SystemPowerReadingEstimate power = SystemPowerEstimator.Estimate(in hardware, _sessionConfig!);
            _writer.AppendHardware(in hardware, in power);
            long powerTicks = Math.Max(hardware.NormalTicks, hardware.HeavyTicks);
            if (powerTicks > _lastPowerTicks && powerTicks >= _writer.StartTicks)
            {
                _lastPowerTicks = powerTicks;
                _energy!.Add(telemetry);
                _systemEnergy!.Add(powerTicks, power);
                _writer.Append(telemetry);
                if (double.IsFinite(hardware.CpuPackageHardwareJoules))
                {
                    if (!double.IsFinite(_firstEmiJoules))
                        _firstEmiJoules = hardware.CpuPackageHardwareJoules;
                    else
                        _lastEmiJoules = hardware.CpuPackageHardwareJoules;
                }
            }
        }

        public void HandleCommand(RecordingCommand command)
        {
            if (command.Action == RecordingAction.AutoStop && (!_automatic || _writer?.Id != command.AutoSessionId))
                return;
            if (command.Action == RecordingAction.AutoStart &&
                (command.Game is null || !Volatile.Read(ref owner._config).AutoRecordOnGameStart ||
                 owner.IsBlocked(command.Game.Game.Process)))
                return;
            RecordingAction action = command.Action == RecordingAction.Toggle
                ? IsRecording ? RecordingAction.Stop : RecordingAction.Start
                : command.Action;
            bool automatic = action == RecordingAction.AutoStart;
            if (action == RecordingAction.AutoStop) action = RecordingAction.Stop;
            if (automatic) action = RecordingAction.Start;

            if (_finalizing)
                command.Reply?.TrySetResult(owner.Error("finalizing"));
            else if (action == RecordingAction.Start)
            {
                if (IsRecording)
                    command.Reply?.TrySetResult(owner.Error("already_recording"));
                else
                {
                    try
                    {
                        MonitorConfig settings = Volatile.Read(ref owner._config);
                        string directory = settings.RecordingDirectory ?? Path.Combine(IpcEndpoint.StateDirectory, "recordings");
                        SensorSubscriptionMask groups = settings.RecordingSensors;
                        if (settings.EnableGpuPowerPolling && (groups & SensorSubscriptionMask.GpuLoad) != 0)
                            groups |= SensorSubscriptionMask.GpuPower;
                        GameSessionContext? game = command.Game ?? Volatile.Read(ref owner._foregroundGame);
                        bool allowReport = game is null ? !owner.IsRecentPresentBlocked() : !owner.IsBlocked(game.Game.Process);
                        _writer = new RecordingWriter(directory, settings.RecordingFormats, groups,
                            allowReport ? owner._reports : null, game?.Game,
                            game?.Hardware ?? Volatile.Read(ref owner._hardwareProfile));
                        _game = game;
                        _automatic = automatic;
                        if (automatic) Volatile.Write(ref owner._autoCapturePid, game!.Game.Process.Pid);
                        _energy = new EnergyIntegrator(TimeSpan.FromMilliseconds(settings.SensorIntervalMs * 3));
                        _systemEnergy = new SystemEnergyIntegrator(settings, TimeSpan.FromSeconds(6));
                        _sessionConfig = settings;
                        _firstEmiJoules = _lastEmiJoules = double.NaN;
                        _lastPowerTicks = 0;
                        _lastSensorTicks = 0;
                        Volatile.Write(ref owner._recordingSensors, (int)(groups | SensorSubscriptionMask.Basic));
                        _startReply = command.Reply;
                        PublishState();
                    }
                    catch (Exception error)
                    {
                        command.Reply?.TrySetResult(owner.Error("recording_failed"));
                        Console.Error.WriteLine(error.Message);
                        PublishState(failed: true);
                    }
                }
            }
            else if (_writer is null)
                command.Reply?.TrySetResult(owner.Error("not_recording"));
            else
            {
                _stopReply = command.Reply;
                Complete();
            }

        }

        public void CheckWriter()
        {
            if (_writer is not { } writer)
                return;

            if (_startReply is not null && writer.Ready.IsCompletedSuccessfully)
            {
                _startReply.TrySetResult(owner.Success("cli.recording_started") with {
                    Recording = new RecordingStarted(writer.Id, writer.StartedUtc) });
                _startReply = null;
            }

            if (!writer.Completion.IsCompleted)
                return;

            bool failed = !writer.Completion.IsCompletedSuccessfully;
            if (!failed)
                _lastSummary = writer.Completion.Result;

            _writer = null;
            _energy = null;
            _systemEnergy = null;
            _sessionConfig = null;
            _game = null;
            _automatic = false;
            Volatile.Write(ref owner._autoCapturePid, 0);
            Volatile.Write(ref owner._recordingSensors, 0);
            _finalizing = false;
            PublishState(failed);
            if (failed)
            {
                IpcResponse error = owner.Error("recording_failed");
                _startReply?.TrySetResult(error);
                _stopReply?.TrySetResult(error);
                Console.Error.WriteLine(writer.Completion.Exception!.GetBaseException().Message);
            }
            else if (_stopReply is not null)
            {
                _stopReply.TrySetResult(owner.Success("cli.recording_stopped") with { Summary = _lastSummary });
            }
            if (!failed && _lastSummary is not null)
                owner.PublishReport(_lastSummary);

            _startReply = null;
            _stopReply = null;
        }

        private void PublishState(bool failed = false) =>
            Volatile.Write(ref owner._recording, new RecordingState(_writer?.Id, _finalizing, _lastSummary, failed,
                _automatic, _game?.Game));

        private void Complete()
        {
            _writer!.Complete(_energy!.GetStatistics(), _systemEnergy!.GetStatistics(),
                double.IsFinite(_lastEmiJoules) ? _lastEmiJoules - _firstEmiJoules : null,
                _game is { } game && owner.IsBlocked(game.Game.Process), Volatile.Read(ref owner._hardwareProfile));
            Volatile.Write(ref owner._recordingSensors, 0);
            _finalizing = true;
            PublishState();
        }

        public void FinishOnShutdown()
        {
            if (_writer is not { } writer)
                return;
            if (IsRecording)
                Complete();

            try { writer.Completion.GetAwaiter().GetResult(); }
            finally { CheckWriter(); }
        }
    }

    [InlineArray(120)]
    private struct FramePlot { private float _first; }

    private struct OverlaySnapshot
    {
        public LiveMetrics Metrics;
        public FramePlot Plot;
        public int PlotCount;
    }

    private sealed class LiveFrameHistory
    {
        private readonly FrameSample[] _history = new FrameSample[4096];
        private readonly float[] _sort = new float[4096];
        private int _next, _count;
        private uint _pid;
        private FrameSource _source;

        public void Add(in FrameSample frame)
        {
            if (frame.ProcessId != _pid || frame.Source != _source)
                _count = 0;
            _pid = frame.ProcessId;
            _source = frame.Source;

            _history[_next] = frame;
            _next = (_next + 1) % _history.Length;
            _count = Math.Min(_count + 1, _history.Length);
        }

        public FrameStatistics Read(long now, FrameSource source, ref OverlaySnapshot snapshot)
        {
            int count = 0;
            long cutoff = now - 2 * Stopwatch.Frequency;
            if (source == _source)
            {
                for (int i = _count; i > 0; i--)
                {
                    FrameSample frame = _history[(_next + _history.Length - i) % _history.Length];
                    if (frame.TimestampTicks >= cutoff)
                        _sort[count++] = frame.FrameTimeMs;
                }
            }

            snapshot.PlotCount = Math.Min(count, 120);
            _sort.AsSpan(count - snapshot.PlotCount, snapshot.PlotCount).CopyTo(snapshot.Plot);
            return FrameAnalyzer.Analyze(_sort.AsSpan(0, count));
        }
    }
}
