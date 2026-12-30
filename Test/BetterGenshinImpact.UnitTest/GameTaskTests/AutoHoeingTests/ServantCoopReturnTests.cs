using BetterGenshinImpact.GameTask.AutoFight.Servant;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Rerun;
using BetterGenshinImpact.GameTask.AutoPathing.Handler;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

public class ServantCoopReturnTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinishingCombatLeavesRouteAndNextFightAvailable(bool voting)
    {
        using var route = new CancellationTokenSource();
        using var fight = new CooperativeFightScope("1", () => false, route.Token);
        var interrupted = await AutoFightHandler.RunFightAsync(fight, route.Token, async token =>
        {
            using var combat = CancellationTokenSource.CreateLinkedTokenSource(token);
            var end = new ServantFightEnd(combat, voting);
            var waiting = Task.Delay(Timeout.Infinite, combat.Token);
            if (voting)
            {
                Assert.False(end.TryFinish(teamConfirmed: false));
                Assert.False(waiting.IsCompleted);
            }
            Assert.True(end.TryFinish(teamConfirmed: voting));
            var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.True(AutoFightHandler.IsFightCancellation(cancellation));
            Assert.False(token.IsCancellationRequested);
            fight.ReturnAfterServantFight = end.Confirmed;
        });
        Assert.False(interrupted);
        Assert.True(fight.ReturnAfterServantFight);
        Assert.False(fight.Token.IsCancellationRequested);
        Assert.False(route.IsCancellationRequested);
        using var next = new CooperativeFightScope("2", () => false, route.Token);
        Assert.False(next.ReturnAfterServantFight);
        Assert.False(next.Token.IsCancellationRequested);
    }

    [Fact]
    public void CancellationFilterDoesNotHideACommandFailure()
    {
        var cancelled = new NormalEndException("取消自动任务");
        Assert.True(AutoFightHandler.IsFightCancellation(new AggregateException(cancelled, new TaskCanceledException())));
        Assert.False(AutoFightHandler.IsFightCancellation(new AggregateException(cancelled, new InvalidOperationException())));
    }

    [Fact]
    public async Task RouteCancellationStillPropagatesDuringHandoff()
    {
        using var route = new CancellationTokenSource();
        using var fight = new CooperativeFightScope("1", () => false, route.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AutoFightHandler.RunFightAsync(fight, route.Token, token =>
            {
                using var combat = CancellationTokenSource.CreateLinkedTokenSource(token);
                new ServantFightEnd(combat, requiresVote: true).TryFinish(teamConfirmed: true);
                route.Cancel();
                return Task.CompletedTask;
            }));
        Assert.False(fight.ReturnAfterServantFight);
    }
}
