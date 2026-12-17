using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using Xunit;
using OpenCvSharp;
using static BetterGenshinImpact.Core.Simulator.Extensions.GIActions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class ArlecchinoRotationTests
{
    private const long Start = 20000;

    // 每次等待推进到下一帧或动作截止时间。记录真实决策层发出的按键，不启动游戏或读系统时钟。
    private sealed class Combat : IArlecchinoCombat
    {
        private readonly SortedDictionary<long, Action> _events = new();
        private readonly HashSet<GIActions> _held = new();
        internal readonly List<(long At, GIActions Action, KeyType Type)> Inputs = new();
        internal readonly ArlecchinoFightState State = new() { Opening = false, NormalSince = Start };
        internal ArlecchinoReading Frame = new()
        {
            Bond = 100, ChangedAt = Start, Skill = SkillCdState.Cooldown, Cooldown = 8
        };
        internal Func<bool>? OnCheck;
        internal bool ConfirmBurst = true;
        internal int Checks;
        internal GIActions[] Pressed => Inputs.Where(i => i.Type != KeyType.KeyUp).Select(i => i.Action).ToArray();

        public long Now { get; private set; } = Start;
        public bool Fast { get; set; }
        public bool Stopped { get; set; }
        public ArlecchinoReading Read() => Frame with { SkillAt = Now, BurstAt = Now };

        internal void After(int ms, Action action) => _events.Add(Now + ms, action);

        internal void ChangeBond(double delta)
        {
            Frame = Frame with
            {
                Bond = Frame.Bond + delta,
                Increases = Frame.Increases + (delta > 0 ? 1 : 0),
                Decreases = Frame.Decreases + (delta < 0 ? 1 : 0),
                IncreasedAt = delta > 0 ? Now : Frame.IncreasedAt,
                ChangedAt = Now
            };
        }

        public void WaitForUpdate(int milliseconds)
        {
            Assert.True(milliseconds > 0 && Now < Start + 30000, "策略未在预期时间内完成");
            var until = Now + milliseconds;
            if (_events.Count > 0 && _events.First().Key <= until)
            {
                var (at, update) = _events.First();
                _events.Remove(at);
                Now = at;
                update();
            }
            else Now = until;
        }

        public void Input(GIActions action, KeyType type)
        {
            Inputs.Add((Now, action, type));
            if (type == KeyType.KeyDown) Assert.True(_held.Add(action));
            if (type == KeyType.KeyUp) Assert.True(_held.Remove(action));
            if (type != KeyType.KeyPress) return;
            Assert.Empty(_held);
            if (action == ElementalSkill && Frame.Skill == SkillCdState.Ready)
                Frame = Frame with { Skill = SkillCdState.Cooldown, Cooldown = 30 };
            if (action == ElementalBurst && ConfirmBurst)
                Frame = Frame with { Red = false, QReady = false, Skill = SkillCdState.Ready, Cooldown = 0 };
        }

        public bool CheckFinished()
        {
            Assert.Empty(_held);
            Checks++;
            return OnCheck?.Invoke() ?? false;
        }

        internal void Run(int duration = 0, int collect = 60, int threshold = 5)
        {
            try { new ArlecchinoRotation(this, State, collect, threshold).Run(duration); }
            finally
            {
                Assert.Empty(_held);
                Assert.False(Fast);
            }
        }
    }

    [Theory]
    [InlineData(28, 160)]
    [InlineData(10, 185)]
    public void CapturedBondBandInterruptsDirectionalChargeAtConfirmation(int width, int expectedMs)
    {
        var game = new Combat();
        game.State.Opening = true;
        var tracker = new ArlecchinoBondTracker();
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        void Sample(long id)
        {
            tracker.Observe(ArlecchinoBondDetector.MeasurePercent(image), game.Now, id);
            game.Frame = game.Frame with
            {
                Bond = tracker.Stable, Increases = tracker.Increases, Decreases = tracker.Decreases,
                ChangedAt = tracker.LastChangedAt, IncreasedAt = tracker.LastIncreaseAt
            };
        }

        Sample(1);
        game.After(20, () => Sample(2));
        game.After(160, () =>
        {
            Cv2.Rectangle(image, new Rect(1060 - width, 1005, width, 4), new Scalar(140, 144, 255), -1);
            Sample(3);
        });
        game.After(170, () => Sample(3)); // 同一缓存帧不能充当第二次确认
        game.After(185, () => Sample(4));
        game.Run();
        Assert.Equal(Start + expectedMs, game.State.WeaponAt);
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + expectedMs, i.At));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpeningIncreaseReleasesKeysImmediatelyAndAttemptsEvenACoolingSkill(bool ready)
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 0, Skill = ready ? SkillCdState.Ready : SkillCdState.Cooldown };
        game.After(137, () => game.ChangeBond(25));
        game.Run();

        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + 137, i.At));
        Assert.Equal(0, game.Checks);
        Assert.Equal(Start + 137, game.State.WeaponAt);
        if (ready) Assert.Equal(game.Inputs.Last().At, game.State.PendingSkillAt);
        else Assert.Null(game.State.PendingSkillAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullBondDecreaseOnlyCountsAsHitWhenCheckAllowsContinuing(bool finished)
    {
        var game = new Combat { OnCheck = () => finished };
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 200 };
        game.After(920, () => game.ChangeBond(-15));
        game.Run();
        Assert.Equal(1, game.Checks);
        Assert.Equal(!finished, game.Pressed.Contains(ElementalSkill));
        if (finished) Assert.Null(game.State.WeaponAt);
        else Assert.Equal(Start + 920, game.State.WeaponAt);
    }

    [Fact]
    public void WholeSearchRunsConsecutivelyThenChecksAndReturnsToNormalWithoutCasting()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.Run();
        Assert.Equal(new[]
        {
            MoveForward, MoveRight, NormalAttack, MoveLeft, MoveForward, NormalAttack, NormalAttack,
            MoveLeft, MoveBackward, NormalAttack, MoveBackward, NormalAttack, NormalAttack,
            MoveBackward, MoveRight, NormalAttack, MoveForward, NormalAttack, NormalAttack
        }, game.Pressed);
        Assert.Equal(1, game.Checks);
        Assert.Null(game.State.WeaponAt);
        var start = game.Now;
        game.Inputs.Clear();
        game.Run();
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
        Assert.Equal(new long[] { 0, 10, 310, 440 }, game.Inputs.Select(i => i.At - start));
        Assert.Equal(490, game.Now - start);
    }

    [Fact]
    public void LostHudReleasesKeysAndDoesNotCountAsAnEmptyBondHit()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(120, () => game.Frame = game.Frame with { Bond = null });
        game.Run();
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + 120, i.At));
        Assert.Equal(0, game.Checks);
        Assert.Null(game.State.WeaponAt);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
    }

    [Fact]
    public void IncreaseThenDecreaseDuringProbePreservesWeaponTime()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.After(150, () => game.ChangeBond(25));
        game.After(600, () => game.ChangeBond(-25));
        game.Run();
        Assert.Equal(Start + 150, game.State.WeaponAt);
        Assert.NotNull(game.State.PendingSkillAt);
    }

    [Fact]
    public void UnconfirmedRedBurstDoesNotLoopOrStartPostBurstActions()
    {
        var game = new Combat { ConfirmBurst = false };
        game.Frame = game.Frame with { Red = true, QReady = true };
        game.Run();
        Assert.Equal(new[] { ElementalBurst }, game.Pressed);
        Assert.True(game.State.NextBurst > game.Now);
    }

    [Fact]
    public void CancellationWhileHoldingTwoDirectionsAndAttackReleasesAllKeys()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(100, () => throw new OperationCanceledException());
        Assert.Throws<OperationCanceledException>(() => game.Run());
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed);
        Assert.Equal(0, game.Checks);
    }

    [Fact]
    public void StopDuringNormalMovementReleasesForwardAndDoesNotContinue()
    {
        var game = new Combat();
        game.After(370, () => game.Stopped = true);
        game.Run(duration: 10000);
        Assert.Equal((Start + 370, MoveForward, KeyType.KeyUp), game.Inputs.Last());
    }

    [Theory]
    [InlineData(1499, 100, 0)]
    [InlineData(1500, 100, 1)]
    [InlineData(1500, 30, 0)]
    public void LostTargetGateRequiresHighBondAndFullStall(int elapsed, double bond, int checks)
    {
        var game = new Combat { OnCheck = () => true };
        game.State.NormalSince = Start - elapsed;
        game.Frame = game.Frame with { Bond = bond, ChangedAt = Start - elapsed };
        game.Run();
        Assert.Equal(checks, game.Checks);
        if (checks > 0) Assert.Empty(game.Inputs);
    }

    [Theory]
    [InlineData(100, -7, false, true)]
    [InlineData(100, 25, false, true)]
    [InlineData(100, 25, true, false)]
    [InlineData(30, 0, false, true)]
    [InlineData(31, 0, false, false)]
    public void ReadySkillProbesWithChargeAndTapAndObservesHitsDuringCheck(
        double bond, double delta, bool finished, bool casts)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready, Bond = bond };
        game.OnCheck = () =>
        {
            if (delta != 0) game.ChangeBond(delta);
            return finished;
        };
        game.Run();
        Assert.Equal(new[] { NormalAttack, NormalAttack }, game.Pressed.Take(2));
        Assert.Equal(casts, game.Pressed.Contains(ElementalSkill));
        if (!finished && !casts) Assert.Equal(MoveForward, game.Pressed[2]);
        else Assert.Equal(1, game.Checks);
        if (casts && delta > 0) Assert.NotNull(game.State.WeaponAt);
        if (delta < 0) Assert.Null(game.State.WeaponAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ImmediateCollectionRetriesOnlyAfterTwoNormalUnitsAndAlwaysCloses(bool firstHit)
    {
        var game = new Combat();
        game.State.PendingSkillAt = Start;
        game.Frame = game.Frame with { Bond = 20, QReady = true };
        if (firstHit) game.After(250, () => game.ChangeBond(25));
        game.Run();
        var expected = firstHit ? new[] { NormalAttack } : new[]
        {
            NormalAttack, NormalAttack, MoveForward, NormalAttack, MoveForward, NormalAttack
        };
        Assert.Equal(expected, game.Pressed);
        Assert.Null(game.State.PendingSkillAt);
        Assert.Equal(firstHit, game.State.WeaponAt.HasValue);
    }

    [Fact]
    public void CollectionThresholdUsesConfiguredPercentAcrossAttackSegments()
    {
        var game = new Combat();
        game.State.PendingSkillAt = Start;
        game.Frame = game.Frame with { Bond = 70 };
        game.Run(collect: 70);
        Assert.Equal(Start, game.State.PendingSkillAt);
        game.After(200, () => game.ChangeBond(25));
        game.Run(collect: 75);
        Assert.Null(game.State.PendingSkillAt);
        Assert.Equal(new[] { NormalAttack, MoveForward, NormalAttack }, game.Pressed);
    }

    [Theory]
    [InlineData(5.0, 5, true, false)]
    [InlineData(5.1, 5, true, true)]
    [InlineData(7.0, 8, true, false)]
    [InlineData(9.0, 8, false, false)]
    public void LowBondRequiresReadyQAndStrictlyGreaterCustomCooldown(
        double cooldown, int threshold, bool ready, bool expectBurst)
    {
        var game = new Combat { ConfirmBurst = false };
        game.Frame = game.Frame with { Bond = 30, QReady = ready, Cooldown = cooldown };
        game.Run(threshold: threshold);
        if (expectBurst) Assert.Equal(new[] { ElementalBurst }, game.Pressed);
        else Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RedInterruptsSearchAndUsesReadySkillBeforeQThenChargesAndRecasts(bool ready)
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Skill = ready ? SkillCdState.Ready : SkillCdState.Cooldown };
        game.After(100, () => game.Frame = game.Frame with { Red = true, QReady = true });
        game.After(ready ? 2900 : 2300, () => game.ChangeBond(25));
        game.Run();
        var expected = new List<GIActions> { MoveForward, MoveRight, NormalAttack };
        if (ready) expected.Add(ElementalSkill);
        expected.AddRange(new[] { ElementalBurst, NormalAttack, ElementalSkill, NormalAttack });
        Assert.Equal(expected, game.Pressed);
        Assert.NotNull(game.State.WeaponAt);
        Assert.Null(game.State.PendingSkillAt);
    }

    [Theory]
    [InlineData(1000, false)]
    [InlineData(15000, true)]
    [InlineData(null, true)]
    public void LowBondBurstWithoutIncreaseUsesWeaponTimeToChooseCheckOrSearch(int? age, bool search)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = 20, QReady = true };
        game.State.WeaponAt = Start - age;
        game.Run();
        Assert.Equal(new[] { ElementalBurst, NormalAttack }, game.Pressed.Take(2));
        Assert.Equal(search ? MoveForward : ElementalSkill, game.Pressed[2]);
        Assert.Equal(1, game.Checks);
        Assert.Equal(!search, game.State.PendingSkillAt.HasValue);
    }
}
