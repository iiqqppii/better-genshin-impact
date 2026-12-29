using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using Xunit;

namespace ServantTargeted;

public class ServantVoteTests
{
    [Fact]
    public void SkippedOpeningImmediatelyContinuesToSkillAndQuietStillRequiresALiveCheck()
    {
        var config = new AutoFightConfig { ServantNormal = "w(2)", ServantBeforeCheck = 1 };
        var options = config.CreateServantOptions(Assert.Fail);
        var gate = new ServantCheckGate(options.BeforeCheckMs);
        var presses = new List<Button>();
        var combat = new ServantCombat(options, (button, stroke) =>
        {
            if (stroke == Stroke.Press) presses.Add(button);
        });
        var tracker = new ServantObservation();
        Checkpoint Tick(long t) => combat.Tick(t, tracker.Observe(t, t == 0 ? 75 : 100, false,
            t < 100 ? SkillCdState.Ready : SkillCdState.Cooldown, BurstReadyState.Unknown));

        gate.Request();
        Tick(0);
        var opening = Tick(50);
        Assert.Equal(Checkpoint.OpeningHit, opening);
        Assert.True(gate.TrySkip(opening, 0, options.SkipCheckMaxVotes));
        gate.Request();
        Tick(55);
        Assert.Equal(new[] { Button.Skill }, presses);
        Tick(155);
        Assert.Equal(new[] { Button.Skill, Button.Skill }, presses);
        Tick(255);
        Assert.Equal(new[] { Button.Skill, Button.Skill, Button.Skill }, presses);
        for (int t = 260; t < 2260; t += 10) Assert.Equal(Checkpoint.None, Tick(t));
        var quiet = Tick(2260);
        Assert.Equal(Checkpoint.Quiet, quiet);
        Assert.False(gate.TrySkip(quiet, 0, options.SkipCheckMaxVotes));
        Assert.True(gate.Take());
        Assert.Equal(3260, gate.Earliest(2260));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, true)]
    [InlineData(2, 1, false)]
    [InlineData(4, 4, true)]
    [InlineData(null, 4, false)]
    [InlineData(-1, 4, false)]
    public void OnlyEligibleChecksCanBeSkipped(int? count, int limit, bool skip)
    {
        foreach (var reason in new[] { Checkpoint.OpeningHit, Checkpoint.OpeningComplete,
                     Checkpoint.TargetFound, Checkpoint.Returned, Checkpoint.BondUnavailable })
        {
            var gate = new ServantCheckGate(400);
            gate.Started(100);
            gate.Request();
            Assert.Equal(skip, gate.TrySkip(reason, count, limit));
            Assert.Equal(!skip, gate.Take());
        }
        foreach (var reason in new[] { Checkpoint.Miss, Checkpoint.Quiet })
        {
            var gate = new ServantCheckGate(400);
            gate.Started(100);
            gate.Request();
            Assert.False(gate.TrySkip(reason, count, limit));
            Assert.True(gate.Take());
            Assert.False(gate.Take());
            Assert.Equal(1600, gate.Earliest(500));
            Assert.Equal(2400, gate.Earliest(2000));
        }
    }

    [Fact]
    public void PollDoesNotBlockOrOverlapAndDropsOldOrMissingCounts()
    {
        bool enabled = false;
        int calls = 0;
        var pending = new TaskCompletionSource<(int Count, bool Terminal)?>();
        var votes = new ServantVotes(() => enabled, () => { calls++; return pending.Task; });
        votes.Poll(0);
        Assert.Equal(0, calls);
        enabled = true;
        votes.Poll(0);
        votes.Poll(100);
        Assert.Null(votes.CountAt(100));
        pending.SetResult((0, false));
        votes.Poll(110);
        Assert.Equal(0, votes.CountAt(110));
        votes.Poll(499);
        Assert.Equal(1, calls);
        pending = new();
        votes.Poll(500);
        votes.Poll(1010);
        Assert.Equal(2, calls);
        Assert.Null(votes.CountAt(1010));
        pending.SetResult((2, false));
        votes.Poll(1015);
        Assert.Equal(2, votes.CountAt(1015));
        enabled = false;
        Assert.Null(votes.CountAt(1015));
        votes.Poll(1020);
        enabled = true;
        Assert.Null(votes.CountAt(1030));
    }

    [Fact]
    public void TerminalStatusWinsEvenWithMaximumSkipThreshold()
    {
        var votes = new ServantVotes(() => true, () => Task.FromResult<(int, bool)?>((2, true)));
        votes.Poll(0);
        votes.Poll(5);
        Assert.True(votes.Finished);
        Assert.Null(votes.CountAt(5));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(3, 3)]
    [InlineData(5, 4)]
    public void LimitFitsFourPlayerParties(int configured, int expected)
    {
        var config = new AutoFightConfig { ServantSkipCheckMaxVotes = configured };
        Assert.Equal(expected, config.CreateServantOptions(Assert.Fail).SkipCheckMaxVotes);
    }
}
