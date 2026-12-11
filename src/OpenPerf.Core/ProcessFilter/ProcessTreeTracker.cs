namespace OpenPerf.Core.ProcessFilter;

/// <summary>Reconciles process snapshots on a control thread and publishes read-only decision maps.</summary>
public sealed class ProcessTreeTracker
{
    private Dictionary<ProcessIdentity, Node> _history = new();
    private Dictionary<uint, ProcessIdentity> _lastLive = new();

    public IReadOnlyDictionary<uint, ProcessFilterDecision> Refresh(
        IEnumerable<ProcessObservation> observations, ProcessFilterConfig filter)
    {
        var live = new Dictionary<uint, ProcessObservation>();
        foreach (ProcessObservation process in observations)
        {
            if (process.Identity is { Pid: > 0, CreationTime: > 0 })
                live[process.Identity.Pid] = process;
        }

        var graph = new Dictionary<ProcessIdentity, Node>(_history);
        var nowLive = new Dictionary<uint, ProcessIdentity>(live.Count);
        foreach (ProcessObservation process in live.Values)
        {
            ProcessIdentity identity = process.Identity;
            ProcessIdentity parent = default;
            if (_history.TryGetValue(identity, out Node old) && old.Parent.CreationTime != 0)
                parent = old.Parent;
            else if (live.TryGetValue(process.ParentPid, out ProcessObservation visible) &&
                visible.Identity.CreationTime < identity.CreationTime)
                parent = visible.Identity;
            else if (_lastLive.TryGetValue(process.ParentPid, out ProcessIdentity prior) &&
                prior.CreationTime < identity.CreationTime)
                parent = prior;

            graph[identity] = new Node(process, parent);
            nowLive[identity.Pid] = identity;
        }

        var decisions = new Dictionary<uint, ProcessFilterDecision>(live.Count);
        var retained = new Dictionary<ProcessIdentity, Node>();
        foreach (ProcessObservation process in live.Values)
        {
            ProcessIdentity link = process.Identity;
            ProcessIdentity? root = null;
            string? matchedRule = null;
            while (graph.TryGetValue(link, out Node node))
            {
                retained.TryAdd(link, node);
                if (matchedRule is null)
                {
                    foreach (ProcessFilterRule rule in filter.EffectiveRules)
                    {
                        if ((link == process.Identity || rule.IncludeChildProcesses) && rule.Matches(node.Process))
                        {
                            root = link;
                            matchedRule = rule.ExecutablePath;
                            break;
                        }
                    }
                }
                if (node.Parent.CreationTime == 0 || node.Parent.CreationTime >= link.CreationTime)
                    break;
                link = node.Parent;
            }
            bool permitted = filter.FilterMode == FilterMode.Whitelist ? matchedRule is not null : matchedRule is null;
            decisions[process.Identity.Pid] = new ProcessFilterDecision(process, permitted, root, matchedRule);
        }

        // Preserve a just-exited parent for a child discovered on the next poll. Live descendants retain their
        // entire ancestry, keyed by creation time, even if a PID is later assigned to another executable.
        foreach (ProcessIdentity previous in _lastLive.Values)
        {
            if (!nowLive.ContainsKey(previous.Pid))
            {
                ProcessIdentity link = previous;
                while (graph.TryGetValue(link, out Node node) && retained.TryAdd(link, node) &&
                    node.Parent.CreationTime > 0 && node.Parent.CreationTime < link.CreationTime)
                    link = node.Parent;
            }
        }

        _history = retained;
        _lastLive = nowLive;
        return decisions;
    }

    private readonly record struct Node(ProcessObservation Process, ProcessIdentity Parent);
}
