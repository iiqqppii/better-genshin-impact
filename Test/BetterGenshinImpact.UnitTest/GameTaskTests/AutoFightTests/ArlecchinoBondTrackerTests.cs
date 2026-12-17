using BetterGenshinImpact.GameTask.AutoFight;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class ArlecchinoBondTrackerTests
{
    private static ArlecchinoBondTracker Start(double baseline = 100)
    {
        var tracker = new ArlecchinoBondTracker();
        tracker.Observe(baseline, 0, 1);
        tracker.Observe(baseline, 30, 2);
        return tracker;
    }

    [Fact]
    public void InitialBaselineRequiresTwoConsistentFreshFrames()
    {
        var tracker = new ArlecchinoBondTracker();
        tracker.Observe(0, 0, 1);
        tracker.Observe(0, 10, 1);
        Assert.Null(tracker.Stable);
        tracker.Observe(100, 30, 2);
        Assert.Null(tracker.Stable);
        tracker.Observe(100, 60, 3);
        Assert.Equal(100d, tracker.Stable);
        Assert.Equal(0, tracker.Increases);
        Assert.Equal(60, tracker.LastChangedAt);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(25)]
    public void LargeIncreaseInterruptsOnFirstValidFrame(double increase)
    {
        var tracker = Start(0);
        tracker.Observe(increase, 45, 3);
        Assert.Equal(increase, tracker.Stable);
        Assert.Equal(1, tracker.Increases);
        Assert.Equal(45, tracker.LastChangedAt);
        Assert.False(tracker.HasCandidate);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(19.99)]
    [InlineData(-1.5)]
    [InlineData(-100)]
    public void SmallerIncreasesAndAllDecreasesNeedTwoDistinctFrames(double delta)
    {
        var tracker = Start();
        tracker.Observe(100 + delta, 60, 3);
        tracker.Observe(100 + delta, 65, 3);
        Assert.True(tracker.HasCandidate);
        Assert.Equal(100d, tracker.Stable);
        Assert.Equal(30, tracker.LastChangedAt);
        tracker.Observe(100 + delta, 80, 4);
        Assert.Equal(100 + delta, tracker.Stable);
        Assert.Equal(delta > 0 ? 1 : 0, tracker.Increases);
        Assert.Equal(delta < 0 ? 1 : 0, tracker.Decreases);
        Assert.False(tracker.HasCandidate);
    }

    [Fact]
    public void DirectionReversalAndJitterDoNotConfirmOldCandidate()
    {
        var tracker = Start();
        tracker.Observe(98, 60, null);
        tracker.Observe(105, 90, null);
        tracker.Observe(99, 120, null);
        Assert.Equal(30, tracker.LastChangedAt);
        Assert.False(tracker.HasCandidate);
        tracker.Observe(98, 150, null);
        tracker.Observe(97, 180, null);
        Assert.Equal(1, tracker.Decreases);
        Assert.Equal(0, tracker.Increases);
        Assert.Equal(180, tracker.LastChangedAt);
    }

    [Fact]
    public void SingleSevereDropDuringDecreaseCannotProducePhantomRebound()
    {
        var tracker = Start();
        tracker.Observe(97, 60, 3);
        tracker.Observe(0, 90, 4);
        tracker.Observe(97, 120, 5);
        Assert.Equal(97d, tracker.Stable);
        Assert.Equal(1, tracker.Decreases);
        Assert.Equal(0, tracker.Increases);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(-1d)]
    [InlineData(201d)]
    public void InvalidReadingClearsCandidateButRetainsShortTermReference(double? invalid)
    {
        var tracker = Start();
        tracker.Observe(95, 60, 3);
        tracker.Observe(invalid, 90, 4);
        Assert.Null(tracker.Stable);
        Assert.False(tracker.HasCandidate);
        tracker.Observe(95, 120, 5);
        Assert.Equal(0, tracker.Decreases);
        tracker.Observe(95, 150, 6);
        Assert.Equal(1, tracker.Decreases);
        Assert.Equal(95d, tracker.Stable);
    }

    [Fact]
    public void DuplicateFramesCannotExtendLifetimeOfBaseline()
    {
        var tracker = Start(0);
        tracker.Observe(0, 200, 2);
        tracker.Observe(0, 400, 2);
        tracker.Observe(25, 410, 3);
        Assert.Null(tracker.Stable);
        tracker.Observe(25, 440, 4);
        Assert.Equal(25d, tracker.Stable);
        Assert.Equal(0, tracker.Increases);
    }

    [Fact]
    public void BothEventsSurviveLongHudOutageWithoutInferringFurtherChanges()
    {
        var tracker = Start();
        tracker.Observe(125, 60, 3);
        tracker.Observe(100, 90, 4);
        tracker.Observe(100, 120, 5);
        tracker.Observe(null, 150, 6);
        tracker.Observe(0, 2000, 7);
        Assert.Null(tracker.Stable);
        tracker.Observe(0, 2030, 8);
        Assert.Equal(0d, tracker.Stable);
        Assert.Equal(1, tracker.Increases);
        Assert.Equal(1, tracker.Decreases);
        Assert.Equal(2030, tracker.LastChangedAt);
    }
}
