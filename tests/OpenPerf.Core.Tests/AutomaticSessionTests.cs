using System.Diagnostics;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;
using OpenPerf.Daemon.AutoSession;
using Xunit;

namespace OpenPerf.Core.Tests;

public sealed class AutomaticSessionTests
{
    private static long At(int seconds) => Stopwatch.Frequency * seconds;

    [Fact]
    public void StablePresentationTriggersOnceAndAnIdleGapRestartsDebouncing()
    {
        var state = new GameSessionStateMachine();
        var game = new GameIdentity(new(5, 100), "Game", "game.exe", null, null);
        Assert.False(state.ShouldStart(game, new(5, At(1)), At(1), 5));
        Assert.False(state.ShouldStart(game, new(5, At(3)), At(3), 5));
        Assert.False(state.ShouldStart(game, new(5, At(5)), At(5), 5));
        Assert.True(state.ShouldStart(game, new(5, At(6)), At(6), 5));
        Assert.False(state.ShouldStart(game, new(5, At(7)), At(7), 5));
        Assert.False(state.ShouldStart(game, new(5, At(7)), At(14), 5));
        Assert.False(state.ShouldStart(game, new(5, At(15)), At(15), 5));
        Assert.False(state.ShouldStart(game, new(5, At(17)), At(17), 5));
        Assert.False(state.ShouldStart(game, new(5, At(19)), At(19), 5));
        Assert.True(state.ShouldStart(game, new(5, At(20)), At(20), 5));
    }

    [Fact]
    public void StopDistinguishesExitedIdentityFromPidReuseAndEnforcesGrace()
    {
        var state = new GameSessionStateMachine();
        var id = Guid.NewGuid();
        var target = new ProcessIdentity(5, 100);
        var live = new Dictionary<uint, ProcessFilterDecision>
        {
            [5] = new(new(target, 0, "game.exe", null), true, null, null)
        };
        Assert.False(state.ShouldStop(id, target, new(5, At(1)), At(1), 15, live));
        Assert.False(state.ShouldStop(id, target, new(5, At(8)), At(20), 15, live));
        Assert.True(state.ShouldStop(id, target, new(5, At(8)), At(23), 15, live));
        Assert.False(state.ShouldStop(id, target, new(5, At(8)), At(24), 15, live));
        live[5] = new(new(new(5, 200), 0, "other.exe", null), true, null, null);
        Assert.True(state.ShouldStop(Guid.NewGuid(), target, new(5, At(25)), At(25), 15, live));
    }
}
