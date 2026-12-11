using System.Diagnostics;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Daemon.AutoSession;

internal readonly record struct FrameActivity(uint ProcessId, long LastPresent);

internal sealed class GameSessionStateMachine
{
    private ProcessIdentity _candidate, _enqueued;
    private long _candidateSince, _lastCandidatePresent;
    private Guid? _observedRecording, _stopQueued;
    private long _lastSessionPresent;

    public bool ShouldStop(Guid id, ProcessIdentity target, FrameActivity activity, long now, int graceSeconds,
        IReadOnlyDictionary<uint, ProcessFilterDecision> processes)
    {
        if (_stopQueued == id) return false;
        if (_observedRecording != id)
        {
            _observedRecording = id;
            _lastSessionPresent = now;
        }

        bool found = processes.TryGetValue(target.Pid, out ProcessFilterDecision process) &&
            process.Process.Identity == target && process.Allowed;
        if (found && activity.ProcessId == target.Pid)
            _lastSessionPresent = Math.Max(_lastSessionPresent, activity.LastPresent);

        if (found && now - _lastSessionPresent < graceSeconds * Stopwatch.Frequency)
            return false;

        _stopQueued = id;
        return true;
    }

    public bool ShouldStart(GameIdentity? candidate, FrameActivity activity, long now, int delaySeconds)
    {
        bool recent = activity.LastPresent > 0 && now - activity.LastPresent <= Stopwatch.Frequency * 2;
        if (candidate is null || candidate.Process.Pid != activity.ProcessId || !recent)
        {
            _candidate = _enqueued = default;
            _lastCandidatePresent = 0;
            return false;
        }

        if (candidate.Process != _candidate || activity.LastPresent - _lastCandidatePresent > Stopwatch.Frequency * 2)
        {
            _candidate = candidate.Process;
            _candidateSince = now;
            _enqueued = default;
        }
        _lastCandidatePresent = activity.LastPresent;

        if (_enqueued == _candidate || now - _candidateSince < delaySeconds * Stopwatch.Frequency)
            return false;

        _enqueued = _candidate;
        return true;
    }
}
