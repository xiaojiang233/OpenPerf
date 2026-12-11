using System.Diagnostics;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Daemon.AutoSession;

internal sealed class ReportEvents
{
    private readonly Lock _lock = new();
    private TaskCompletionSource<ReportNotice> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ReportNotice? _latest;
    private long _uiActiveUntil;

    public void MarkUiActive(bool active) =>
        Volatile.Write(ref _uiActiveUntil, active ? Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency : 0);

    public bool HasActiveUi => Stopwatch.GetTimestamp() < Volatile.Read(ref _uiActiveUntil);

    public void Publish(Guid id, string path)
    {
        TaskCompletionSource<ReportNotice> previous;
        ReportNotice ready;
        lock (_lock)
        {
            ready = new ReportNotice((_latest?.Sequence ?? 0) + 1, id, path);
            _latest = ready;
            previous = _pending;
            _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult(ready);
    }

    public async Task<ReportNotice?> WaitAsync(long? after, CancellationToken cancellationToken)
    {
        Task<ReportNotice> pending;
        lock (_lock)
        {
            if (_latest is { } known && after is { } cursor && known.Sequence > cursor)
                return known;
            pending = _pending.Task;
        }

        try { return await pending.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }
}
