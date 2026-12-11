using System.Text.Json.Serialization;

namespace OpenPerf.Core.ProcessFilter;

public enum FilterMode { Blacklist, Whitelist }

public sealed record ProcessFilterRule(string ExecutablePath, bool MatchByFileNameFallback = false, bool IncludeChildProcesses = true)
{
    internal bool Matches(in ProcessObservation process)
    {
        if (Path.IsPathFullyQualified(ExecutablePath) && process.ExecutablePath is { } image &&
            string.Equals(Normalize(ExecutablePath), Normalize(image), StringComparison.OrdinalIgnoreCase))
            return true;
        return MatchByFileNameFallback &&
            string.Equals(Path.GetFileName(ExecutablePath.Replace('\\', '/')), process.ExecutableName, StringComparison.OrdinalIgnoreCase);
    }

    internal static string Normalize(string path) => Path.GetFullPath(path).Replace('\\', '/');
}

public sealed record ProcessFilterConfig(FilterMode FilterMode = FilterMode.Blacklist, ProcessFilterRule[]? Rules = null)
{
    private static readonly ProcessFilterRule LegacyExplorerRule = new("explorer.exe", true);

    private static readonly ProcessFilterRule[] Defaults =
    [
        // Explorer launches Steam and other game launchers, so this rule must match Explorer alone.
        LegacyExplorerRule with { IncludeChildProcesses = false }, new("dwm.exe", true), new("SearchHost.exe", true),
        new("OpenPerf.UI.exe", true), new("OpenPerf.Daemon.exe", true),
        new("chrome.exe", true), new("msedge.exe", true), new("firefox.exe", true),
        new("devenv.exe", true, false), new("Code.exe", true, false)
    ];

    public static ProcessFilterConfig CreateDefault() => new(FilterMode.Blacklist, (ProcessFilterRule[])Defaults.Clone());

    public ProcessFilterConfig UpgradeLegacyDefaults()
    {
        if (FilterMode == FilterMode.Blacklist && Rules is { } rules && rules.Length == Defaults.Length &&
            rules[0] == LegacyExplorerRule && rules.AsSpan(1).SequenceEqual(Defaults.AsSpan(1)))
            return CreateDefault();

        return this;
    }

    [JsonIgnore]
    public ReadOnlySpan<ProcessFilterRule> EffectiveRules => Rules ??
        (FilterMode == FilterMode.Blacklist ? Defaults : []);

    public void Validate()
    {
        if (FilterMode is not (FilterMode.Blacklist or FilterMode.Whitelist))
            throw new ArgumentOutOfRangeException(nameof(FilterMode));
        if (Rules is null)
            return;
        if (Rules.Length > 128)
            throw new ArgumentException("At most 128 process rules can be configured.", nameof(Rules));
        foreach (ProcessFilterRule rule in Rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.ExecutablePath) || rule.ExecutablePath.Length > 1024 ||
                rule.ExecutablePath.IndexOf('\0') >= 0 ||
                !rule.ExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                (!rule.MatchByFileNameFallback && !Path.IsPathFullyQualified(rule.ExecutablePath)))
                throw new ArgumentException("A process rule requires an absolute .exe path or filename matching.", nameof(Rules));
            if (Path.IsPathFullyQualified(rule.ExecutablePath)) _ = ProcessFilterRule.Normalize(rule.ExecutablePath);
        }
    }
}

public readonly record struct ProcessIdentity(uint Pid, long CreationTime);
public readonly record struct ProcessObservation(ProcessIdentity Identity, uint ParentPid, string ExecutableName, string? ExecutablePath);
public readonly record struct ProcessFilterDecision(
    ProcessObservation Process, bool Allowed, ProcessIdentity? MatchedRoot, string? MatchedRule);
