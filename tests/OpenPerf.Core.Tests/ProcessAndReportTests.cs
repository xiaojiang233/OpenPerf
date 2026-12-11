using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;
using Xunit;

namespace OpenPerf.Core.Tests;

public sealed class ProcessAndReportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultBlacklistAllowsGamesLaunchedFromExplorer(bool useSavedLegacyDefaults)
    {
        var filter = ProcessFilterConfig.CreateDefault();
        if (useSavedLegacyDefaults)
        {
            filter.Rules![0] = new("explorer.exe", MatchByFileNameFallback: true);
            filter = filter.UpgradeLegacyDefaults();
        }

        var explorer = new ProcessObservation(new(4, 100), 0, "explorer.exe", null);
        var steam = new ProcessObservation(new(5, 150), 4, "steam.exe", null);
        var launcher = new ProcessObservation(new(6, 200), 5, "launch.exe", null);
        var protectedLauncher = new ProcessObservation(new(7, 250), 6, "start_protected_game.exe", null);
        var game = new ProcessObservation(new(8, 300), 7, "VRChat.exe", null);
        var tracker = new ProcessTreeTracker();

        IReadOnlyDictionary<uint, ProcessFilterDecision> decisions =
            tracker.Refresh([explorer, steam, launcher, protectedLauncher, game], filter);
        Assert.False(decisions[4].Allowed);
        Assert.True(decisions[8].Allowed);
        Assert.True(tracker.Refresh([explorer, steam, game], filter)[8].Allowed);
    }

    [Fact]
    public void UpgradePreservesCustomExplorerChildRule()
    {
        var custom = new ProcessFilterConfig(FilterMode.Blacklist, [new("explorer.exe", true)]);
        Assert.Same(custom, custom.UpgradeLegacyDefaults());
    }

    [Fact]
    public void BlacklistInheritanceSurvivesParentExitAndPidReuse()
    {
        var tracker = new ProcessTreeTracker();
        var filter = new ProcessFilterConfig(FilterMode.Blacklist, [new("launcher.exe", true)]);
        var launcher = new ProcessObservation(new(4, 100), 0, "Launcher.EXE", null);
        var game = new ProcessObservation(new(5, 150), 4, "game.exe", null);
        var helper = new ProcessObservation(new(6, 200), 5, "helper.exe", null);
        Assert.False(tracker.Refresh([launcher, game, helper], filter)[6].Allowed);

        var unrelated = new ProcessObservation(new(4, 250), 0, "unrelated.exe", null);
        var newChild = new ProcessObservation(new(7, 270), 4, "worker.exe", null);
        IReadOnlyDictionary<uint, ProcessFilterDecision> snapshot = tracker.Refresh([unrelated, game, helper, newChild], filter);
        Assert.Equal(launcher.Identity, snapshot[6].MatchedRoot);
        Assert.False(snapshot[5].Allowed);
        Assert.True(snapshot[7].Allowed);
        snapshot = tracker.Refresh([unrelated, helper, newChild], filter);
        Assert.False(snapshot[6].Allowed);
        Assert.True(snapshot[4].Allowed);
    }

    [Fact]
    public void WhitelistRequiresExactPathUnlessFilenameFallbackIsEnabled()
    {
        var tracker = new ProcessTreeTracker();
        string path = Path.GetFullPath(Path.Combine("games", "game.exe"));
        var filter = new ProcessFilterConfig(FilterMode.Whitelist, [new(path, IncludeChildProcesses: false)]);
        var root = new ProcessObservation(new(4, 100), 0, "GAME.EXE", path.ToUpperInvariant());
        var child = new ProcessObservation(new(5, 200), 4, "child.exe", null);
        var other = new ProcessObservation(new(6, 300), 0, "game.exe", Path.GetFullPath(Path.Combine("other", "game.exe")));
        var snapshot = tracker.Refresh([root, child, other], filter);
        Assert.True(snapshot[4].Allowed);
        Assert.False(snapshot[5].Allowed);
        Assert.False(snapshot[6].Allowed);

        snapshot = tracker.Refresh([root, child, other], new ProcessFilterConfig(FilterMode.Whitelist, [new("game.exe", true)]));
        Assert.True(snapshot[5].Allowed);
        Assert.True(snapshot[6].Allowed);
    }

    [Fact]
    public void ReportUsesTimeWeightedFpsBucketsAndFiniteSensorSamples()
    {
        var report = new GameReportEngine();
        report.Observe("disk.read_bytes_per_second", 1e6);
        report.Observe("disk.read_bytes_per_second", double.NaN);
        report.Observe("disk.read_bytes_per_second", 3e6);
        float[] durations = [40, 20, 10, 5];
        FrameStatistics frames = FrameAnalyzer.Analyze(durations);
        var summary = new SessionSummary(Guid.NewGuid(), DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddSeconds(1), 1, frames, SessionEnergy.Empty, 0, 0, null, null, null, "summary.json");
        GamePerformanceReport output = report.Build(summary, durations, null, GameHardware.Unknown, true);
        Assert.Equal(4, output.Frames.FrameCount);
        Assert.Equal(200, output.Frames.MaxFps);
        Assert.Equal(25, output.Frames.MinFps);
        Assert.Equal(40, output.Frames.P95FrameTimeMs);
        Assert.Equal(1, output.Frames.StutterFrames);
        Assert.Equal(40d / 75d * 100, output.Frames.FpsTimeDistribution[0].TimePercent, 10);
        Assert.Equal(100, output.Frames.FpsTimeDistribution.Sum(x => x.TimePercent), 8);
        Assert.Equal(new MetricStatistics(1, 2, 3, 2), output.Sensors["disk.read_mb_per_second"]);
        Assert.Equal(MetricStatistics.Unavailable, output.Sensors["cpu.temperature_c"]);
        Assert.True(output.Frames.IncludesSimulatedFrames);
    }
}
