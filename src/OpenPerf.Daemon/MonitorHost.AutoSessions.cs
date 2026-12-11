using System.Diagnostics;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;
using OpenPerf.Daemon.AutoSession;
#if OPENPERF_WINDOWS
using OpenPerf.Platform.Windows;
#endif

namespace OpenPerf.Daemon;

internal sealed partial class MonitorHost
{
    private readonly ReportStore _reports = new(Path.Combine(IpcEndpoint.StateDirectory, "reports"));
    private readonly ReportEvents _reportEvents = new();
    private readonly OpenPerf.Core.Engine.AtomicSnapshot<FrameActivity> _presentActivity = new(default);
    private IReadOnlyDictionary<uint, ProcessFilterDecision>? _processDecisions = null;
    private GameSessionContext? _foregroundGame = null;
    private GameHardware _hardwareProfile = GameHardware.Unknown;
    private Thread? _autoSessionThread = null;
    private uint _autoCapturePid = 0;

    private sealed record GameSessionContext(GameIdentity Game, GameHardware Hardware);

    private void StartAutoSessions()
    {
#if OPENPERF_WINDOWS
        _autoSessionThread = StartWorker("OpenPerf game sessions", RunAutoSessions, ThreadPriority.BelowNormal);
#endif
    }

#if OPENPERF_WINDOWS
    private void RunAutoSessions()
    {
        using var observer = new WindowsProcessObserver();
        var tree = new ProcessTreeTracker();
        var transitions = new GameSessionStateMachine();
        WaitHandle stop = _stopping.Token.WaitHandle;
        while (!_stopping.IsCancellationRequested)
        {
            MonitorConfig settings = Volatile.Read(ref _config);
            ProcessFilterConfig filter = settings.ProcessFilter ?? new ProcessFilterConfig();
            ProcessObservation[] observed = observer.Observe();
            if (observed.Length == 0)
            {
                if (stop.WaitOne(500)) break;
                continue;
            }

            IReadOnlyDictionary<uint, ProcessFilterDecision> processes = tree.Refresh(observed, filter);
            Volatile.Write(ref _processDecisions, processes);
            GameHardware hardware = observer.Hardware(_sensors.Read());
            Volatile.Write(ref _hardwareProfile, hardware);
            GameSessionContext? candidate = null;
            if (observer.TryGameWindow(settings.TargetProcessId, out GameWindowTarget target) &&
                processes.TryGetValue(target.ProcessId, out ProcessFilterDecision decision) && decision.Allowed)
            {
                ProcessObservation process = decision.Process;
                GameIdentity? known = Volatile.Read(ref _foregroundGame)?.Game;
                GameIdentity identity = known?.Process == process.Identity
                    ? known
                    : MakeGameIdentity(process, target.TopLevelHandle);
                candidate = new GameSessionContext(identity, hardware);
            }
            Volatile.Write(ref _foregroundGame, candidate);

            long now = Stopwatch.GetTimestamp();
            FrameActivity activity = _presentActivity.Read();
            RecordingState state = Volatile.Read(ref _recording);
            if (state is { Automatic: true, Id: { } sessionId, Game: { } active, Finalizing: false })
            {
                if (transitions.ShouldStop(sessionId, active.Process, activity, now, settings.AutoStopGraceSeconds, processes))
                    _commands.Enqueue(new RecordingCommand(RecordingAction.AutoStop, AutoSessionId: sessionId));
            }
            else if (state.Id is null && settings.AutoRecordOnGameStart &&
                transitions.ShouldStart(candidate?.Game, activity, now, settings.AutoStartDelaySeconds))
            {
                _commands.Enqueue(new RecordingCommand(RecordingAction.AutoStart, Game: candidate));
            }

            if (stop.WaitOne(500)) break;
        }
    }

    private static GameIdentity MakeGameIdentity(in ProcessObservation process, nint window)
    {
        string? title = WindowsProcessObserver.WindowTitle(window);
        return new GameIdentity(process.Identity, string.IsNullOrWhiteSpace(title)
            ? Path.GetFileNameWithoutExtension(process.ExecutableName) : title, process.ExecutableName, process.ExecutablePath, title);
    }
#endif

    private bool AllowsOverlay(uint pid)
    {
        if (pid == 0)
            return true;

        return Volatile.Read(ref _processDecisions) is { } snapshot &&
            snapshot.TryGetValue(pid, out ProcessFilterDecision decision) && decision.Allowed;
    }

    private bool IsBlocked(ProcessIdentity identity) => Volatile.Read(ref _processDecisions) is { } snapshot &&
        snapshot.TryGetValue(identity.Pid, out ProcessFilterDecision decision) && decision.Process.Identity == identity && !decision.Allowed;

    private bool IsRecentPresentBlocked()
    {
        FrameActivity activity = _presentActivity.Read();
        return Stopwatch.GetTimestamp() - activity.LastPresent <= Stopwatch.Frequency * 2 &&
            Volatile.Read(ref _processDecisions) is { } snapshot &&
            snapshot.TryGetValue(activity.ProcessId, out ProcessFilterDecision decision) && !decision.Allowed;
    }

    internal string? ResolveUiExecutablePath()
    {
        MonitorConfig settings = Volatile.Read(ref _config);
        if (settings.ReportUiExecutablePath is { Length: > 0 } configured && File.Exists(configured))
            return configured;

        string exeName = OperatingSystem.IsWindows() ? "OpenPerf.UI.exe" : "OpenPerf.UI";
        string adjacent = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(adjacent))
            return adjacent;

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            string candidateRelease = Path.Combine(dir.FullName, "src", "OpenPerf.UI", "bin", "Release", "net10.0", exeName);
            if (File.Exists(candidateRelease))
                return candidateRelease;

            string candidateDebug = Path.Combine(dir.FullName, "src", "OpenPerf.UI", "bin", "Debug", "net10.0", exeName);
            if (File.Exists(candidateDebug))
                return candidateDebug;
        }
        return null;
    }

    private void PublishReport(SessionSummary summary)
    {
        if (summary.ReportPath is not { } path)
            return;
        _reportEvents.Publish(summary.SessionId, path);
        MonitorConfig settings = Volatile.Read(ref _config);
        if (!settings.AutoOpenReportOnExit || _stopping.IsCancellationRequested ||
            _reportEvents.HasActiveUi || ResolveUiExecutablePath() is not { } executable)
            return;

        ThreadPool.QueueUserWorkItem(static state =>
        {
            try
            {
                var start = new ProcessStartInfo(state.Path) { UseShellExecute = true };
                start.ArgumentList.Add("--report");
                start.ArgumentList.Add(state.Id.ToString("D"));
                using Process? process = Process.Start(start);
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                Console.Error.WriteLine(error.Message);
            }
        }, (Path: executable, Id: summary.SessionId), preferLocal: false);
    }

    private async Task<IpcResponse> HandleReportRequest(IpcRequest request, CancellationToken stop)
    {
        if (request.Command == IpcCommands.WaitForReport)
        {
            ReportNotice? ready = await _reportEvents.WaitAsync(request.AfterEventSequence, stop).ConfigureAwait(false);
            return ready is null ? new IpcResponse(true) : new IpcResponse(true, Event: "report_ready", ReportReady: ready);
        }

        try
        {
            if (request.Command == IpcCommands.ListReports)
                return request.ReportOffset < 0 ? Error("invalid_request") : new IpcResponse(true, Reports: _reports.List(request.ReportOffset));
            if (request.ReportId is not { } id || id == Guid.Empty)
                return Error("invalid_request");

            if (request.Command == IpcCommands.DeleteReport)
                return _reports.Delete(id) ? new IpcResponse(true) : Error("report_not_found");

            var report = _reports.Get(id);
            return report is null ? Error("report_not_found") : new IpcResponse(true, Report: report);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return Error("report_io");
        }
    }

    private IpcResponse TestProcess(uint? pid)
    {
        uint selected = pid ?? _presentActivity.Read().ProcessId;
        return Volatile.Read(ref _processDecisions) is { } processes && processes.TryGetValue(selected, out ProcessFilterDecision decision)
            ? new IpcResponse(true, ProcessDecision: decision)
            : Error("process_unavailable");
    }
}
