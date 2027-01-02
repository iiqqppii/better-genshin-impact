using System.Text.Json;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using OpenCvSharp;
using Xunit;

namespace ServantTargeted;

public class ServantTests
{
    [Fact]
    public void OldConfigAndGroupSettingsRemainIndependentAcrossFights()
    {
        var global = JsonSerializer.Deserialize<AutoFightConfig>("""{"ArlecchinoAutoEnabled":true,"SkillCdForQ":15}""")!;
        var group = new AutoFightConfig
        {
            ServantEnabled = true, ServantCheckActiveAvatar = false, ServantCollectOpening = true, ServantBeforeCheck = 0,
            ServantNormal = "attack(0.2)", ServantSearch = "???", ServantCooldownForBurst = 8
        };
        var warnings = new List<string>();
        var original = global.CreateServantOptions(warnings.Add);
        var first = group.CreateServantOptions(warnings.Add);
        Assert.True(global.ArlecchinoAutoEnabled);
        Assert.Equal(15, global.SkillCdForQ);
        Assert.False(global.ServantEnabled);
        Assert.True(original.CheckActiveAvatar);
        Assert.False(first.CheckActiveAvatar);
        Assert.False(group.ArlecchinoAutoEnabled);
        Assert.False(original.CollectOpening);
        Assert.Equal(60, original.CollectBelow);
        Assert.Equal(600, original.ChargeDelayMs);
        Assert.Equal(5, original.CooldownForBurst);
        Assert.Equal(400, original.BeforeCheckMs);
        Assert.Equal(135, original.TurnDegrees);
        Assert.Single(warnings);
        Assert.Equal(0, first.BeforeCheckMs);
        Assert.Equal(8, first.CooldownForBurst);
        Assert.Equal(ServantScript.Parse(ServantScript.Search), first.Search);
        group.ServantNormal = "attack(0.3)";
        Assert.Equal(200, first.Normal.Sum(step => step.Duration));
        var restored = JsonSerializer.Deserialize<AutoFightConfig>(JsonSerializer.Serialize(group))!;
        Assert.True(restored.ServantEnabled);
        Assert.False(restored.ServantCheckActiveAvatar);
        Assert.Equal(300, restored.CreateServantOptions(warnings.Add).Normal.Sum(step => step.Duration));
    }

    private sealed class Fight
    {
        public readonly List<(Button, Stroke)> Sent = [];
        public readonly List<string> Logs = [];
        public readonly ServantCombat Combat;
        public long Time;
        public ServantFrame Frame = new(0, 80, 0, 0, false, SkillCdState.Ready, BurstReadyState.Unknown);

        public Fight(AutoFightConfig config)
        {
            Combat = new(config.CreateServantOptions(Assert.Fail), (key, stroke) => Sent.Add((key, stroke)), Logs.Add);
        }

        public Fight(bool openingCharge = false, int chargeDelayMs = 0)
        {
            var options = new ServantOptions(ServantScript.Parse("w(0.1)"), ServantScript.Parse("a(0.2)"), ServantScript.Parse("a(0.2)"),
                ServantScript.Parse(ServantScript.Search), openingCharge, 60, 5, 400, 135, ChargeDelayMs: chargeDelayMs);
            Combat = new(options, (key, stroke) => Sent.Add((key, stroke)), Logs.Add);
        }

        public Checkpoint Tick(int elapsed = 5)
        {
            Time += elapsed;
            return Combat.Tick(Time, Frame with { Time = Time });
        }

        public Checkpoint Until(Phase target)
        {
            for (int i = 0; i < 1500; i++)
            {
                var result = Tick();
                if (Combat.Current == target) return result;
                Assert.Equal(Checkpoint.None, result);
            }
            throw new Exception($"未进入 {target}，当前 {Combat.Current}");
        }

        public void OpenWithSkill(bool waitForRepeats = true)
        {
            // 测试低契收契时，从有附魔的普攻起手，再让这次攻击把契降到指定值。
            var target = Frame;
            if (target.IsLowBond) Frame = Frame with { Bond = 35 };
            Tick();
            Frame = target.IsLowBond ? target with { Decreases = 1 } : target with { Increases = 1 };
            Assert.Equal(Checkpoint.OpeningHit, Tick());
            Assert.Equal(Phase.OpeningSkill, Combat.Current);
            Assert.Equal((Button.W, Stroke.Up), Sent.Last());
            Assert.DoesNotContain((Button.Skill, Stroke.Press), Sent);
            Tick(1500);
            Assert.Equal((Button.Skill, Stroke.Press), Sent.Last());
            if (waitForRepeats) RepeatSkill();
        }

        public void RepeatSkill()
        {
            int count = Sent.Count;
            Assert.Equal((Button.Skill, Stroke.Press), Sent.Last());
            for (int i = 0; i < 2; i++)
            {
                Tick(99);
                Assert.Equal(count + i, Sent.Count);
                Tick(1);
                Assert.Equal(count + i + 1, Sent.Count);
                Assert.Equal((Button.Skill, Stroke.Press), Sent.Last());
            }
        }

        public void ToProbe(double bond)
        {
            Frame = Frame with { Bond = bond };
            if (!Frame.IsLowBond) Assert.Equal(Checkpoint.OpeningComplete, Until(Phase.Main));
            Assert.Equal(Checkpoint.None, Tick(1500));
            Assert.Equal(Phase.Probe, Combat.Current);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(29.375)]
    public void LowOpeningGoesStraightToReadyWithoutOpeningOrCheck(double bond)
    {
        var f = new Fight(openingCharge: true);
        f.Frame = f.Frame with { Bond = bond };
        Assert.Equal(Checkpoint.None, f.Tick());
        Assert.Equal(Phase.Probe, f.Combat.Current);
        Assert.Empty(f.Sent);
    }

    [Fact]
    public void FirstReliableLowSampleStopsOpeningAndFirstSkillResultDoesNotWaitForPair()
    {
        var f = new Fight(new AutoFightConfig { ServantOpening = "w(0.2)" });
        f.Frame = f.Frame with { Bond = null, Skill = SkillCdState.Unknown };
        f.Tick();
        Assert.Equal(Phase.Opening, f.Combat.Current);
        f.Frame = f.Frame with { Bond = 25 };
        Assert.Equal(Checkpoint.None, f.Tick());
        Assert.Equal((Button.W, Stroke.Up), f.Sent.Last());
        f.Tick();
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        Assert.Equal(Checkpoint.None, f.Tick());
        Assert.Equal(Phase.Probe, f.Combat.Current);
        Assert.Equal((Button.Attack, Stroke.Up), f.Sent.Last());
    }

    [Fact]
    public void FourSpecialAttacksKeepEveryMouseAndMovementEventInOrder()
    {
        const string script = """
            mousedown,wait(0.01),mouseup,wait(0.3),keydown(w),wait(0.13),keyup(w),wait(0.05),
            mousedown,wait(0.01),mouseup,wait(0.3),keydown(s),wait(0.13),keyup(s),wait(0.05),
            mousedown,wait(0.01),mouseup,wait(0.3),keydown(a),wait(0.13),keyup(a),wait(0.05),
            mousedown,wait(0.01),mouseup,wait(0.3),keydown(d),wait(0.13),keyup(d),wait(0.05)
            """;
        var config = new AutoFightConfig();
        var options = config.CreateServantOptions(Assert.Fail);
        Assert.Equal(ServantScript.Parse(script), options.Normal.Concat(options.SecondNormal));
        var trace = new List<(long, Button, Stroke)>();
        long now = 0;
        var combat = new ServantCombat(options,
            (key, stroke) => trace.Add((now, key, stroke)));
        for (; now < 3925; now += 5)
        {
            var frame = new ServantFrame(now, 25, 0, 0, false, SkillCdState.Cooldown, BurstReadyState.Unknown);
            Assert.Equal(Checkpoint.None, combat.Tick(now, frame));
        }
        var expected = new List<(long, Button, Stroke)>();
        long start = 5;
        foreach (var direction in new[] { Button.W, Button.S, Button.A, Button.D, Button.W, Button.S, Button.A, Button.D })
        {
            expected.Add((start, Button.Attack, Stroke.Down));
            expected.Add((start + 10, Button.Attack, Stroke.Up));
            expected.Add((start + 310, direction, Stroke.Down));
            expected.Add((start + 440, direction, Stroke.Up));
            start += 490;
        }
        Assert.Equal(expected, trace);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void QuietAtEitherPairBoundaryChecksBeforeTheNextClick(int count)
    {
        var f = new Fight(new AutoFightConfig());
        f.Frame = f.Frame with { Bond = 25, Skill = SkillCdState.Cooldown };
        f.Tick();
        f.Tick();
        // 第二轮开始前最后一次减契距中点已经超过 1.5 秒，第一轮结束时还未到期。
        var end = count == 2 ? 2940 : 1960;
        Checkpoint result = Checkpoint.None;
        for (var elapsed = 5; elapsed <= end; elapsed += 5)
        {
            if (elapsed == end) f.Frame = f.Frame with { QuietThrough = f.Time + 5 };
            result = f.Tick();
        }
        Assert.Equal(Checkpoint.Quiet, result);
        Assert.Equal(count == 2 ? 6 : 4, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.Equal((count == 2 ? Button.S : Button.D, Stroke.Up), f.Sent.Last());
        f.Sent.Clear();
        f.Tick(400);
        f.Tick();
        f.Tick(10);
        f.Tick(300);
        Assert.Equal((count == 2 ? Button.A : Button.W, Stroke.Down), f.Sent.Last());
    }

    [Fact]
    public void SlowDirectionDispatchCannotConsumeTheMovementHold()
    {
        long clock = 0;
        var movement = new List<(long, Stroke)>();
        var combat = new ServantCombat(new AutoFightConfig().CreateServantOptions(Assert.Fail),
            (button, stroke) =>
            {
                if (button != Button.W) return;
                if (stroke == Stroke.Down) clock += 160;
                movement.Add((clock, stroke));
            }, inputClock: () => clock);
        void Tick(long at)
        {
            clock = at;
            combat.Tick(at, new ServantFrame(at, 10, 0, 0, false, SkillCdState.Cooldown, BurstReadyState.Unknown));
        }
        Tick(0);
        Tick(5);
        Tick(15);
        Tick(315);
        Tick(480);
        Tick(604);
        Assert.Equal((475L, Stroke.Down), Assert.Single(movement));
        Tick(605);
        Assert.Equal((605L, Stroke.Up), movement.Last());
    }

    [Theory]
    [InlineData(2, 985)]
    [InlineData(4, 1965)]
    public void ReadySkillAtEitherBoundaryWaitsForTheFinalFiftyMilliseconds(int hits, int boundary)
    {
        var f = new Fight(new AutoFightConfig());
        f.Frame = f.Frame with { Bond = 10, Skill = SkillCdState.Cooldown };
        while (f.Time < boundary - 45) Assert.Equal(Checkpoint.None, f.Tick());
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        f.Tick(49);
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.Equal((hits == 2 ? Button.S : Button.D, Stroke.Up), f.Sent.Last());
        f.Tick(1);
        Assert.Equal(Phase.Probe, f.Combat.Current);
        Assert.Equal(hits, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.DoesNotContain((Button.Attack, Stroke.Press), f.Sent);
    }

    [Fact]
    public void CustomNormalRunsAsOneUnitEvenIfItHasMoreThanTwoAttacks()
    {
        var f = new Fight(new AutoFightConfig
        {
            ServantNormal = "keydown(w),attack(0.8),keyup(w),wait(0.05),attack(0.4)",
            ServantSecondNormal = "d(0.3)"
        });
        f.Frame = f.Frame with { Bond = 10, Skill = SkillCdState.Cooldown };
        f.Tick();
        f.Tick();
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        f.Until(Phase.Probe);
        Assert.Equal(1260, f.Time);
        Assert.Equal(6, f.Sent.Count(k => k == (Button.Attack, Stroke.Press)));
        Assert.Equal((Button.W, Stroke.Down), f.Sent[0]);
        Assert.Equal((Button.W, Stroke.Up), f.Sent[5]);
        Assert.DoesNotContain((Button.D, Stroke.Down), f.Sent);
    }

    [Fact]
    public void MainHighAndRetryEachRotateWithoutAdvancingOtherUnits()
    {
        var f = new Fight(new AutoFightConfig
        {
            ServantNormal = "w(0.1),s(0.1)",
            ServantSecondNormal = "a(0.1),d(0.1)",
            ServantSkillCharge = "keypress(E),mousedown,wait(0.1),mouseup"
        });
        f.Combat.Returned();
        f.Frame = f.Frame with { Bond = 50, Skill = SkillCdState.Cooldown };
        foreach (var (first, second) in new[] { (Button.W, Button.S), (Button.A, Button.D), (Button.W, Button.S) })
        {
            f.Tick(1000);
            Assert.Equal(Phase.Normal, f.Combat.Current);
            f.Tick();
            Assert.Equal((first, Stroke.Down), f.Sent.Last());
            f.Frame = f.Frame with { Skill = SkillCdState.Ready };
            f.Tick(100);
            Assert.Equal((second, Stroke.Down), f.Sent.Last());
            f.Tick(100);
            Assert.Equal(Phase.Probe, f.Combat.Current);

            f.Until(Phase.High);
            f.Tick();
            Assert.Equal((first, Stroke.Down), f.Sent.Last());
            f.Frame = f.Frame with { Bond = f.Frame.Bond - 1, Decreases = f.Frame.Decreases + 1 };
            Assert.Equal(Checkpoint.TargetFound, f.Tick());
            Assert.Equal((first, Stroke.Up), f.Sent.Last());
            f.Tick(400);
            Assert.Equal(Phase.Collect, f.Combat.Current);
            f.Tick(100);
            Assert.Equal(Phase.RetryNormal, f.Combat.Current);
            f.Tick();
            Assert.Equal((first, Stroke.Down), f.Sent.Last());
            f.Tick(100);
            Assert.Equal((second, Stroke.Down), f.Sent.Last());
            f.Tick(100);
            Assert.Equal(Phase.Main, f.Combat.Current);
            f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        }
    }

    [Fact]
    public void HighMissChecksAfterOneUnitAndAlternatesOnNextReadySkill()
    {
        var f = new Fight(new AutoFightConfig());
        f.ToProbe(70);
        foreach (var last in new[] { Button.S, Button.D, Button.S })
        {
            f.Until(Phase.High);
            f.Sent.Clear();
            Assert.Equal(Checkpoint.Miss, f.Until(Phase.Main));
            Assert.Equal(2, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
            Assert.Equal((last, Stroke.Up), f.Sent.Last());
            f.Tick(400);
            Assert.Equal(Phase.Probe, f.Combat.Current);
        }
    }

    [Fact]
    public void PausingAnActiveUnitDoesNotSkipItsPartner()
    {
        var f = new Fight(new AutoFightConfig { ServantNormal = "w(0.1)", ServantSecondNormal = "a(0.2)" });
        f.Frame = f.Frame with { Bond = 10, Skill = SkillCdState.Cooldown };
        f.Tick();
        f.Tick();
        f.Tick(40);
        f.Combat.Pause(f.Time);
        f.Tick(500);
        f.Tick(60);
        Assert.Equal((Button.A, Stroke.Down), f.Sent.Last());
        f.Tick(200);
        Assert.Equal((Button.W, Stroke.Down), f.Sent.Last());
    }

    [Fact]
    public void DefaultNormalChecksReadyAfterSecondMovementBeforeThirdClick()
    {
        var f = new Fight(new AutoFightConfig());
        f.Frame = f.Frame with { Bond = 10, Skill = SkillCdState.Cooldown };
        f.Tick();
        f.Tick();
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        Assert.Equal(Checkpoint.None, f.Until(Phase.Probe));
        Assert.Equal(new[] { (Button.Attack, Stroke.Down), (Button.Attack, Stroke.Up),
            (Button.W, Stroke.Down), (Button.W, Stroke.Up), (Button.Attack, Stroke.Down),
            (Button.Attack, Stroke.Up), (Button.S, Stroke.Down), (Button.S, Stroke.Up) }, f.Sent);
    }

    [Fact]
    public void MidpointWithoutActionKeepsTheLastTwoDirectionsAndQuietWindow()
    {
        var f = new Fight(new AutoFightConfig());
        f.Frame = f.Frame with { Bond = 25, Skill = SkillCdState.Cooldown };
        f.Tick();
        Checkpoint check;
        do
        {
            f.Frame = f.Frame with { QuietThrough = f.Time };
            check = f.Tick();
        } while (check == Checkpoint.None && f.Time < 2500);
        Assert.Equal(Checkpoint.Quiet, check);
        Assert.Equal(4, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.Equal(new[] { Button.W, Button.S, Button.A, Button.D },
            f.Sent.Where(k => k.Item1 != Button.Attack && k.Item2 == Stroke.Down).Select(k => k.Item1));
    }

    [Fact]
    public void PendingCollectionStillInterruptsAnAttackPairImmediately()
    {
        var f = new Fight(new AutoFightConfig { ServantOpening = "w(0.1)", ServantNormal = "attack(0.8)", ServantChargeDelay = 0 });
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick();
        Assert.True(f.Combat.Pending);
        f.Frame = f.Frame with { Bond = 50, Decreases = 1 };
        f.Tick(199);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        Assert.Equal(1, f.Sent.Count(k => k == (Button.Attack, Stroke.Press)));
    }

    [Fact]
    public void AttackMacroChecksLowBondBurstAtSameBoundaryAsReadySkill()
    {
        var f = new Fight(new AutoFightConfig { ServantNormal = "attack(0.4)" });
        f.Frame = f.Frame with { Bond = 10, Skill = SkillCdState.Cooldown, Seconds = 20 };
        f.Tick();
        f.Tick();
        f.Frame = f.Frame with { Burst = BurstReadyState.Ready };
        f.Tick(200);
        Assert.Equal(Phase.Normal, f.Combat.Current);
        f.Tick(200);
        Assert.Equal(Phase.ConfirmBurst, f.Combat.Current);
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent.Last());
        Assert.Equal(2, f.Sent.Count(k => k == (Button.Attack, Stroke.Press)));
    }

    [Theory]
    [InlineData(0, 5d, false)]
    [InlineData(0, 5.01, true)]
    [InlineData(25, 10d, true)]
    [InlineData(29.375, 5d, false)] // 37px
    [InlineData(29.375, 5.01, true)]
    [InlineData(29.38125, 25d, false)] // 37.01px
    [InlineData(30, 10d, false)] // 38px
    [InlineData(30.01, 25d, false)]
    [InlineData(0, null, false)]
    public void LowBondBurstOnlyAtMainBoundary(double bond, double? seconds, bool burst)
    {
        var f = new Fight();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown, Bond = bond, Seconds = seconds, Burst = BurstReadyState.Ready };
        if (bond <= 29.375)
        {
            Assert.Equal(Checkpoint.None, f.Tick());
            Assert.DoesNotContain((Button.W, Stroke.Down), f.Sent);
        }
        else
        {
            Assert.Equal(Checkpoint.OpeningComplete, f.Until(Phase.Main));
            Assert.DoesNotContain((Button.Burst, Stroke.Press), f.Sent);
            f.Tick(400);
        }
        Assert.Equal(burst, f.Sent.Contains((Button.Burst, Stroke.Press)));
        Assert.Equal(burst, f.Logs.Contains("按下 Q（低契，重置 E）"));
        Assert.DoesNotContain((Button.Skill, Stroke.Press), f.Sent);
    }

    [Fact]
    public void EmergencyInterruptsOpeningAndBeatsLowBondEvenWithCoolingSkill()
    {
        var f = new Fight();
        f.Tick();
        f.Frame = f.Frame with { Red = true, Bond = 20, Seconds = 20, Skill = SkillCdState.Cooldown, Burst = BurstReadyState.Ready };
        f.Tick();
        Assert.Equal((Button.W, Stroke.Up), f.Sent[^2]);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent[^1]);
        f.RepeatSkill();
        f.Tick(100);
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent[^1]);
        f.Frame = f.Frame with { Red = false, Burst = BurstReadyState.Cooldown };
        f.Tick(150);
        Assert.Equal(Phase.Recover, f.Combat.Current);
        f.Tick(2000);
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.Single(f.Sent.Where(a => a.Item1 == Button.Burst));
        Assert.Equal(new[] { "按下 E（第 1 次，红血保命）", "按下 E（第 2 次）", "按下 E（第 3 次）",
            "按下 Q（红血保命）", "已确认 Q 进入冷却" }, f.Logs);
    }

    [Theory]
    [InlineData(true, 80, true)]
    [InlineData(false, 60, false)]
    [InlineData(false, 59, true)]
    public void OpeningFollowUpStartsBeforeCooldownConfirmation(bool enabled, double bond, bool expect)
    {
        var f = new Fight(enabled);
        f.Frame = f.Frame with { Bond = bond };
        f.OpenWithSkill();
        Assert.Equal(expect ? Phase.Collect : Phase.Normal, f.Combat.Current);
        f.Frame = f.Frame with { Skill = SkillCdState.Unknown };
        f.Tick();
        Assert.Equal((expect ? Button.Attack : Button.A, Stroke.Down), f.Sent[^1]);
        Assert.False(f.Combat.Pending);
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown, Bond = bond };
        f.Tick(100);
        Assert.True(f.Combat.Pending);
        Assert.Equal(expect, f.Combat.Current == Phase.Collect);
        Assert.NotNull(f.Combat.SkillConfirmedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissedSkillReturnsToProbeAfterNormalAttacks(bool charge)
    {
        var f = new Fight(charge);
        f.OpenWithSkill();
        // 模拟 E 按键未生效，分类一直为 Ready。
        f.Until(Phase.Probe);
        Assert.Contains((Button.A, Stroke.Down), f.Sent);
        Assert.Equal(charge ? 1 : 0, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.Equal(3, f.Sent.Count(k => k.Item1 == Button.Skill));
        Assert.False(f.Combat.Pending);
        Assert.Null(f.Combat.SkillConfirmedAt);
    }

    [Fact]
    public void CachedSkillCooldownCannotConfirmANewPress()
    {
        var f = new Fight();
        f.OpenWithSkill(waitForRepeats: false);
        long pressed = f.Time;
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown, SkillsAt = pressed - 10 };
        f.Tick(100);
        Assert.False(f.Combat.Pending);
        Assert.Null(f.Combat.SkillConfirmedAt);
        f.Frame = f.Frame with { SkillsAt = pressed + 490 };
        f.Tick(410);
        Assert.True(f.Combat.Pending);
        Assert.Equal(pressed + 490, f.Combat.SkillConfirmedAt);
    }

    [Fact]
    public void CachedBurstCooldownCannotConfirmANewPress()
    {
        var f = new Fight();
        f.Frame = f.Frame with { Red = true, Burst = BurstReadyState.Ready };
        f.Tick();
        f.RepeatSkill();
        f.Tick(100);
        long pressed = f.Time;
        f.Frame = f.Frame with { Red = false, Burst = BurstReadyState.Cooldown, SkillsAt = pressed - 10 };
        f.Tick(100);
        Assert.Equal(Phase.ConfirmBurst, f.Combat.Current);
        f.Frame = f.Frame with { SkillsAt = pressed + 490 };
        f.Tick(400);
        Assert.Equal(Phase.Recover, f.Combat.Current);
    }

    [Fact]
    public void OpeningOptionCommitsChargeEvenIfBondAndSkillAreUnreadableAfterCheck()
    {
        var f = new Fight(true);
        f.Tick();
        f.Frame = f.Frame with { Increases = 1 };
        Assert.Equal(Checkpoint.OpeningHit, f.Tick());
        f.Frame = f.Frame with { Skill = SkillCdState.Unknown, Bond = null };
        f.Tick(400);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent[^1]);
        f.RepeatSkill();
        f.Tick();
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent[^1]);
        f.Tick(450);
        Assert.Equal((Button.Attack, Stroke.Up), f.Sent[^1]);
        Assert.Equal(Checkpoint.BondUnavailable, f.Tick(150));
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void RedAfterOpeningCheckTakesPriorityWithoutDuplicatingSkill()
    {
        var f = new Fight(true);
        f.Tick();
        f.Frame = f.Frame with { Increases = 1 };
        Assert.Equal(Checkpoint.OpeningHit, f.Tick());
        f.Sent.Clear();
        f.Frame = f.Frame with { Red = true, Skill = SkillCdState.Unknown, Burst = BurstReadyState.Ready };
        f.Tick(400);
        f.RepeatSkill();
        f.Tick(100);
        Assert.Equal(new[] { (Button.Skill, Stroke.Press), (Button.Skill, Stroke.Press),
            (Button.Skill, Stroke.Press), (Button.Burst, Stroke.Press) }, f.Sent);
    }

    [Fact]
    public void OpeningChargeOptionRunsBeforeMainLowBondBurst()
    {
        var f = new Fight(true);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Burst = BurstReadyState.Ready, Skill = SkillCdState.Cooldown, Bond = 20, Seconds = 10 };
        f.Tick(100);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        Assert.DoesNotContain((Button.Burst, Stroke.Press), f.Sent);
    }

    [Fact]
    public void NoPendingOnUnconfirmedSkill()
    {
        var f = new Fight(true);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Unknown };
        f.Tick(950);
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick();
        Assert.False(f.Combat.Pending);
        Assert.Contains("未能确认 E 进入冷却", f.Logs);
        Assert.DoesNotContain("已确认 E 进入冷却", f.Logs);
    }

    [Fact]
    public void FailedCollectionRetriesOnceAndKeepsSkillWithoutLoopingAtLowBond()
    {
        var f = new Fight(true);
        f.Frame = f.Frame with { Bond = 35 };
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        f.Until(Phase.Main);
        Assert.True(f.Combat.Pending);
        f.Tick();
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.Equal(2, f.Sent.Count(s => s == (Button.Attack, Stroke.Down)));
        Assert.Single(f.Sent.Where(s => s == (Button.A, Stroke.Down)));
        Assert.Equal(new[] { "按下 E（第 1 次，开场命中）", "按下 E（第 2 次）", "按下 E（第 3 次）",
            "已确认 E 进入冷却", "开始重击（收契）", "开始重击（补收契）" }, f.Logs);
        Assert.True(f.Combat.WeaponAvailable(f.Time));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnreadableChargePreservesSkillEvenWhenCooldownArrivesLate(bool confirmBeforeCharge)
    {
        var f = new Fight(chargeDelayMs: 150);
        f.Frame = f.Frame with { Bond = 35 };
        f.OpenWithSkill(waitForRepeats: false);
        f.Frame = f.Frame with { Skill = confirmBeforeCharge ? SkillCdState.Cooldown : SkillCdState.Unknown };
        f.Tick(100);
        Assert.Equal(confirmBeforeCharge, f.Combat.Pending);
        Assert.DoesNotContain((Button.Attack, Stroke.Down), f.Sent);
        f.Frame = f.Frame with { Bond = null };
        f.Tick(100);
        Assert.Equal(3, f.Sent.Count(k => k.Item1 == Button.Skill));
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent.Last());
        f.Tick();
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        Assert.Equal(confirmBeforeCharge, f.Combat.Pending);
        f.Tick(450);
        Assert.Equal(Checkpoint.BondUnavailable, f.Tick(150));

        f.Frame = f.Frame with { Bond = 100, Skill = SkillCdState.Cooldown };
        f.Tick(50);
        f.Frame = f.Frame with { Bond = 59 };
        f.Tick();
        f.Tick();
        Assert.True(f.Combat.Pending);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        Assert.Equal(2, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturningBeforeAnyCollectionGainKeepsTheSkill(bool chargeStarted)
    {
        var f = new Fight(true, 600);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        Assert.True(f.Combat.Pending);
        if (chargeStarted) f.Tick(500);
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        Assert.True(f.Combat.Pending);
        f.Frame = f.Frame with { Bond = 59 };
        f.Tick(1000);
        f.Tick();
        Assert.Equal(Phase.Collect, f.Combat.Current);
        Assert.Equal(chargeStarted ? 2 : 1, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.True(f.Combat.Pending);
    }

    [Fact]
    public void NextConfirmedSkillCanCollectAtThresholdAfterAnOpeningCharge()
    {
        var f = new Fight(true);
        f.OpenWithSkill();
        f.Tick();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown, Bond = 200, Increases = 2, WeaponGainAt = f.Time + 5 };
        f.Until(Phase.Main);
        Assert.False(f.Combat.WeaponAvailable(f.Time));
        f.Frame = f.Frame with { Bond = 59, Decreases = 1 };
        f.Tick(15000);
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.Single(f.Sent.Where(k => k == (Button.Attack, Stroke.Down)));
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        f.Until(Phase.Probe);
        f.Frame = f.Frame with { Bond = 84, Increases = 3 };
        f.Until(Phase.Skill);
        f.Sent.Clear();
        f.Tick();
        f.RepeatSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        Assert.True(f.Combat.Pending);
        f.Frame = f.Frame with { Bond = 59, Decreases = 2 };
        f.Tick();
        Assert.True(f.Combat.Pending);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent.First());
        Assert.Single(f.Sent.Where(k => k == (Button.Attack, Stroke.Down)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateGainCancelsRetryButOnlyFullBondConsumesThisSkill(bool weaponOnly)
    {
        var f = new Fight(true);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Until(Phase.RetryNormal);
        f.Tick();
        var tracker = new ServantObservation();
        tracker.Observe(f.Time, 80, false, SkillCdState.Cooldown, BurstReadyState.Unknown);
        f.Frame = tracker.Observe(f.Time + 100, weaponOnly ? 105 : 200, false,
            SkillCdState.Cooldown, BurstReadyState.Unknown);
        f.Tick(100);
        f.Frame = f.Frame with { Bond = 59, Decreases = 1 };
        f.Until(Phase.Main);
        Assert.Equal(weaponOnly, f.Combat.Pending);
        Assert.Single(f.Sent.Where(k => k == (Button.Attack, Stroke.Down)));
        f.Tick();
        f.Tick();
        Assert.Equal(weaponOnly ? Phase.Collect : Phase.Normal, f.Combat.Current);
        Assert.Equal(weaponOnly ? 2 : 1, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.False(f.Combat.WeaponAvailable(f.Time));
    }

    [Fact]
    public void LowBondChargeDelayStartsAtThePressAndDoesNotNeedSkillClassification()
    {
        var f = new Fight(chargeDelayMs: 650);
        f.Frame = f.Frame with { Bond = 59 };
        f.OpenWithSkill(waitForRepeats: false);
        f.Frame = f.Frame with { Skill = SkillCdState.Unknown };
        f.RepeatSkill();
        f.Tick(449);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent.Last());
        f.Tick(1);
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        f.Tick(449);
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        f.Tick(1);
        Assert.Equal((Button.Attack, Stroke.Up), f.Sent.Last());
        Assert.DoesNotContain((Button.A, Stroke.Down), f.Sent);
    }

    [Fact]
    public void LateLowBondInterruptsNormalWithoutWaitingForTheCooldownRead()
    {
        var f = new Fight(chargeDelayMs: 600);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Bond = 59, Skill = SkillCdState.Unknown };
        f.Tick(30);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        f.Tick(370);
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        Assert.DoesNotContain((Button.A, Stroke.Down), f.Sent);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ForcedInterruptionClearsOutstandingPresses(int presses)
    {
        var f = new Fight(true);
        f.OpenWithSkill(waitForRepeats: false);
        if (presses == 2) f.Tick(100);
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        f.Frame = f.Frame with { Skill = SkillCdState.Unknown };
        f.Tick(50);
        f.Tick(100);
        Assert.Equal(presses, f.Sent.Count(s => s.Item1 == Button.Skill));
        Assert.DoesNotContain((Button.Attack, Stroke.Down), f.Sent);
    }

    [Fact]
    public void StaleSkillAfterHudLossDoesNotSendDelayedRepeats()
    {
        var f = new Fight();
        f.OpenWithSkill(waitForRepeats: false);
        f.Frame = f.Frame with { HudHidden = true };
        Assert.Equal(Checkpoint.None, f.Tick(200));
        f.Frame = f.Frame with { HudHidden = false };
        Assert.Equal(Checkpoint.None, f.Tick(700));
        Assert.Single(f.Sent.Where(s => s.Item1 == Button.Skill));
        Assert.DoesNotContain((Button.A, Stroke.Down), f.Sent);
    }

    [Fact]
    public void RepeatsPreserveTheFirstConfirmationAndDoNotRearmTheCharge()
    {
        var f = new Fight(true);
        f.OpenWithSkill(waitForRepeats: false);
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        var confirmed = f.Time;
        Assert.Equal(confirmed, f.Combat.SkillConfirmedAt);
        f.Tick(100);
        Assert.Equal(3, f.Sent.Count(k => k.Item1 == Button.Skill));
        Assert.True(f.Combat.Pending);
        f.Tick();
        f.Frame = f.Frame with { Bond = 200, Increases = 2 };
        f.Until(Phase.Main);
        Assert.Equal(confirmed, f.Combat.SkillConfirmedAt);
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void EmergencyDuringChargeDelayDoesNotStartAChargeOrFourthPress()
    {
        var f = new Fight(chargeDelayMs: 600);
        f.Frame = f.Frame with { Bond = 35 };
        f.OpenWithSkill();
        f.Frame = f.Frame with { Red = true, Burst = BurstReadyState.Ready };
        f.Tick(250);
        Assert.Equal(Phase.ConfirmBurst, f.Combat.Current);
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent.Last());
        Assert.Equal(3, f.Sent.Count(k => k.Item1 == Button.Skill));
        Assert.DoesNotContain((Button.Attack, Stroke.Down), f.Sent);
    }

    [Theory]
    [InlineData(40, 65, true)]
    [InlineData(40, 159.9, true)]
    [InlineData(40, 160, true)]
    [InlineData(40, 160.1, false)]
    [InlineData(40, 190, false)]
    [InlineData(175, 199, true)]
    [InlineData(175, 200, false)]
    [InlineData(200, 200, false)]
    public void CollectionRequiresGainAbove120OrFullBond(double before, double after, bool keep)
    {
        var f = new Fight(openingCharge: before >= 60);
        f.Frame = f.Frame with { Bond = before };
        f.OpenWithSkill();
        f.Tick();
        f.Frame = f.Frame with { Bond = after, Increases = after > before ? 2 : 1 };
        f.Tick(100);
        // 先看到增契，后读到 E 进入冷却。即使契量随后下降，也要记住收契结果。
        f.Frame = f.Frame with { Bond = 59, Decreases = 1, Skill = SkillCdState.Cooldown };
        f.Tick(350);
        f.Tick(150);
        Assert.Equal(Phase.Main, f.Combat.Current);
        Assert.Equal(keep, f.Combat.Pending);
        f.Tick();
        f.Tick();
        Assert.Equal(keep ? Phase.Collect : Phase.Normal, f.Combat.Current);
        Assert.Equal(keep ? 2 : 1, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
    }

    [Theory]
    [InlineData(199)]
    [InlineData(200)]
    public void FullBondBetweenCombatTicksConsumesSkillWithoutCountingOnePointAsAHit(double initial)
    {
        var f = new Fight(true);
        f.Frame = f.Frame with { Bond = 199 };
        f.OpenWithSkill();
        var tracker = new ServantObservation();
        ServantFrame Read(long time, double bond) =>
            tracker.Observe(time, bond, false, SkillCdState.Cooldown, BurstReadyState.Unknown);

        Read(f.Time, initial);
        Read(f.Time + 10, 200);
        f.Frame = Read(f.Time + 100, 199);
        f.Tick(100);
        Assert.True(f.Combat.Pending); // 按键前已结束的满契不计入本次重击
        Assert.True(f.Combat.WeaponAvailable(f.Time));
        Read(f.Time + 100, 200);
        f.Frame = Read(f.Time + 120, 199);
        Assert.Equal(0, f.Frame.Increases);
        Assert.Equal(0, f.Frame.Decreases);
        f.Tick(120);
        Assert.False(f.Combat.Pending);
        Assert.False(f.Combat.WeaponAvailable(f.Time));
        f.Until(Phase.Main);
        Assert.Single(f.Sent.Where(k => k == (Button.Attack, Stroke.Down)));
        tracker.Reset();
        Assert.Null(Read(f.Time, 199).FullBondAt);
    }

    [Fact]
    public void ChargeUsesBondAtMouseDownAndCountsSplitGains()
    {
        var f = new Fight(chargeDelayMs: 600);
        f.Frame = f.Frame with { Bond = 10 };
        f.OpenWithSkill();
        f.Frame = f.Frame with { Bond = 35, Increases = 2, Skill = SkillCdState.Cooldown };
        f.Tick(600);
        f.Frame = f.Frame with { Bond = 155, Increases = 3 };
        f.Tick(300);
        Assert.True(f.Combat.Pending);
        f.Frame = f.Frame with { Bond = 165, Increases = 4 };
        f.Tick(150);
        f.Tick(150);
        Assert.False(f.Combat.Pending);
        Assert.Equal(Phase.Main, f.Combat.Current);
    }

    [Fact]
    public void RetryMeasuresGainFromItsOwnCharge()
    {
        var f = new Fight(true);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Until(Phase.RetryNormal);
        f.Frame = f.Frame with { Bond = 30, Decreases = 1 };
        f.Until(Phase.RetryCollect);
        f.Tick();
        Assert.True(f.Combat.Pending);
        f.Frame = f.Frame with { Bond = 155, Increases = 2 };
        f.Until(Phase.Main);
        Assert.False(f.Combat.Pending);
        Assert.Equal(2, f.Sent.Count(k => k == (Button.Attack, Stroke.Down)));
    }

    [Fact]
    public void WeaponGainOf25TracksWeaponWindowButKeepsSkill()
    {
        var f = new Fight(true);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        f.Tick();
        f.Tick(450);
        long trigger = f.Time + 149;
        f.Frame = f.Frame with { Increases = 2, Bond = 105, WeaponGainAt = trigger };
        f.Tick(149);
        Assert.True(f.Combat.Pending);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        f.Tick(1);
        Assert.Equal(Phase.Main, f.Combat.Current);
        Assert.True(f.Combat.Pending);
        Assert.False(f.Combat.WeaponAvailable(trigger + 14999));
        Assert.True(f.Combat.WeaponAvailable(trigger + 15000));
    }

    [Theory]
    [InlineData(0, 25, nameof(Phase.Search))]
    [InlineData(4, 25, nameof(Phase.Search))]
    [InlineData(5, 25, nameof(Phase.High))]
    [InlineData(6, 25, nameof(Phase.High))]
    [InlineData(9, 25, nameof(Phase.High))]
    [InlineData(5, 151, nameof(Phase.High))]
    [InlineData(5, 150, nameof(Phase.Probe))]
    [InlineData(5, 130, nameof(Phase.Probe))]
    [InlineData(5, 31, nameof(Phase.Probe))]
    [InlineData(50, 149, nameof(Phase.Probe))]
    [InlineData(50, 150, nameof(Phase.High))]
    public void WeaponSizedGainOrRiseToFullSkipsTheNextProbe(int start, int gain, string expected)
    {
        var f = new Fight();
        f.Frame = f.Frame with { Bond = start };
        f.OpenWithSkill();
        f.Tick();
        var observer = new ServantObservation();
        observer.Observe(f.Time, start, false, SkillCdState.Cooldown, BurstReadyState.Unknown);
        var up = observer.Observe(f.Time + 100, start + gain, false, SkillCdState.Cooldown, BurstReadyState.Unknown);
        f.Frame = up with { Increases = f.Frame.Increases + up.Increases };
        f.Tick(100);
        f.Until(Phase.Main);
        Assert.Equal(gain <= 120, f.Combat.Pending);
        Assert.Single(f.Sent.Where(k => k == (Button.Attack, Stroke.Down)));
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        f.Tick(1000);
        Assert.Equal(expected, f.Combat.Current.ToString());
    }

    [Fact]
    public void FirstProbeHitReleasesKeysAndDoesNotWaitForTheSecondCharge()
    {
        var f = new Fight();
        f.ToProbe(45);
        f.Tick();
        f.Tick(200);
        f.Frame = f.Frame with { Increases = 1, Bond = 70, WeaponGainAt = f.Time + 350 };
        Assert.Equal(Checkpoint.None, f.Tick(350));
        Assert.Equal(Phase.Skill, f.Combat.Current);
        Assert.Contains((Button.W, Stroke.Up), f.Sent);
        Assert.Contains((Button.Attack, Stroke.Up), f.Sent);
        Assert.DoesNotContain((Button.S, Stroke.Down), f.Sent);
        Assert.Equal("开始重击（向前试探）", Assert.Single(f.Logs));
        f.Tick();
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent.Last());
        f.RepeatSkill();
        f.Tick(500);
        Assert.Equal(3, f.Sent.Count(k => k.Item1 == Button.Skill));
    }

    [Theory]
    [InlineData(45, false)]
    [InlineData(31, false)]
    [InlineData(29, true)]
    [InlineData(5, true)]
    public void LateWeaponGainInterruptsHighAttackOrSearchAndUsesTheConfirmedSkill(double bond, bool low)
    {
        var f = new Fight();
        f.ToProbe(bond);
        f.Until(low ? Phase.Search : Phase.High);
        f.Frame = f.Frame with { Facing = new(0, 0) };
        f.Tick();
        f.Tick();
        var gain = f.Time + 100;
        f.Frame = f.Frame with { Increases = 1, Bond = bond + 25, WeaponGainAt = gain, Skill = SkillCdState.Unknown };
        Assert.Equal(Checkpoint.None, f.Tick(100));
        Assert.Equal(Phase.Skill, f.Combat.Current);
        Assert.Equal((low ? Button.S : Button.A, Stroke.Up), f.Sent.Last());
        f.Tick();
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent.Last());
        Assert.False(f.Combat.WeaponAvailable(gain + 14999));
        Assert.True(f.Combat.WeaponAvailable(gain + 15000));
    }

    [Fact]
    public void FirstProbeHitBeforeTheSecondPressSurvivesAFollowingDecrease()
    {
        var f = new Fight();
        f.ToProbe(45);
        f.Tick();
        f.Tick(200);
        f.Tick(450);
        f.Tick(100);
        f.Tick(150);
        // 战斗线程拿到快照时，第一段重击的增契已经被一次减契覆盖，第二段也已按下。
        long gain = f.Time - 50;
        f.Frame = f.Frame with { Increases = 1, Decreases = 1, Bond = 62, WeaponGainAt = gain };
        f.Tick();
        Assert.Equal(Phase.Skill, f.Combat.Current);
        Assert.Contains((Button.S, Stroke.Up), f.Sent);
        Assert.False(f.Combat.WeaponAvailable(gain + 14999));
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public void ProbeLooksBackOneSkillPollButDoesNotReuseOlderGains(int age, bool hit)
    {
        var f = new Fight();
        Assert.Equal(Checkpoint.OpeningComplete, f.Until(Phase.Main));
        f.Frame = f.Frame with { Increases = 1, WeaponGainAt = f.Time + 1500 - age };
        f.Tick(1500);
        f.Tick();
        Assert.Equal(hit ? Phase.Skill : Phase.Probe, f.Combat.Current);
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void LateWindowUsesGainTimeWithoutBlockingNormalAttacks(int delay, bool hit)
    {
        var f = new Fight();
        f.ToProbe(50);
        f.Until(Phase.High);
        long gain = f.Time + delay;
        f.Tick();
        Assert.Equal((Button.A, Stroke.Down), f.Sent.Last());
        f.Frame = f.Frame with { Increases = 1, Bond = 75, WeaponGainAt = gain };
        var check = f.Tick(delay);
        Assert.Equal(hit ? Checkpoint.None : Checkpoint.Miss, check);
        Assert.Equal(hit ? Phase.Skill : Phase.Main, f.Combat.Current);
        Assert.Equal(!hit, f.Combat.WeaponAvailable(f.Time));
    }

    [Fact]
    public void LateProcKeepsEmergencyBurstPriority()
    {
        var f = new Fight();
        f.ToProbe(50);
        f.Until(Phase.High);
        f.Tick();
        f.Frame = f.Frame with { Red = true, Burst = BurstReadyState.Ready,
            Increases = 1, Bond = 75, WeaponGainAt = f.Time + 100 };
        f.Tick(100);
        Assert.Equal(Phase.Emergency, f.Combat.Current);
        f.RepeatSkill();
        f.Tick(100);
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent.Last());
        Assert.Equal(3, f.Sent.Count(k => k.Item1 == Button.Skill));
    }

    [Fact]
    public void HighBondHitAfterProbeMissUsesNormalComboAfterCheck()
    {
        var f = new Fight(SeparateCombos());
        f.ToProbe(50);
        f.Until(Phase.High);
        f.Frame = f.Frame with { Bond = 45, Decreases = 1 };
        Assert.Equal(Checkpoint.TargetFound, f.Tick());
        f.Frame = f.Frame with { Bond = null, Skill = SkillCdState.Unknown };
        f.Tick(400);
        Assert.Equal((Button.A, Stroke.Down), f.Sent.Last());
        Assert.Equal(Phase.Collect, f.Combat.Current);
    }

    private static AutoFightConfig SeparateCombos() => new()
    {
        ServantSkillCharge = "a(0.1),keypress(E),mousedown,wait(0.4),mouseup",
        ServantProbeSkillCharge = "d(0.1),keypress(E),mousedown,wait(0.5),mouseup"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProbeComboHandlesOrdinaryIncreaseOrDelayedWeaponGain(bool delayed)
    {
        var f = new Fight(SeparateCombos());
        f.ToProbe(10);
        if (delayed) f.Until(Phase.Search);
        else
        {
            f.Tick();
            f.Tick(200);
        }
        f.Frame = f.Frame with { Bond = 35, Increases = 1, WeaponGainAt = delayed ? f.Time + 5 : null };
        Assert.Equal(Checkpoint.None, f.Until(Phase.Collect));
        Assert.Equal((Button.D, Stroke.Down), f.Sent.Last());
        f.Frame = f.Frame with { WeaponGainAt = f.Frame.WeaponGainAt ?? f.Time - 5 };
        f.Tick(50);
        f.Tick(50);
        Assert.Equal(Phase.Collect, f.Combat.Current);
        Assert.Equal(1, f.Sent.Count(k => k == (Button.D, Stroke.Down)));
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent[^2]);
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
    }

    [Fact]
    public void LowBondSearchWithNoGainUsesNormalCombo()
    {
        var f = new Fight(SeparateCombos());
        f.ToProbe(0);
        f.Until(Phase.Search);
        for (int i = 0; i < 2; i++)
        {
            f.Frame = f.Frame with { Facing = new(0, 0) };
            f.Until(Phase.Strike);
            f.Frame = f.Frame with { Facing = new(180, 0) };
            f.Until(Phase.Evaluate);
            Assert.Equal(i == 1 ? Checkpoint.TargetFound : Checkpoint.None, f.Tick());
        }
        f.Tick(400);
        Assert.Equal((Button.A, Stroke.Down), f.Sent.Last());
    }

    [Fact]
    public void ProbeGainStartsCooldownAtTheFirstHitAndCollectionDoesNotExtendIt()
    {
        var f = new Fight();
        f.ToProbe(10);
        f.Tick();
        f.Tick(200);
        long first = f.Time + 300;
        f.Frame = f.Frame with { Increases = 1, Bond = 35, WeaponGainAt = first };
        f.Tick(300);
        Assert.False(f.Combat.WeaponAvailable(first));
        Assert.Equal(Phase.Skill, f.Combat.Current);
        f.Tick();
        Assert.Equal(Phase.Collect, f.Combat.Current);
        f.RepeatSkill();
        f.Tick();
        f.Frame = f.Frame with { Increases = 2, Bond = 60, WeaponGainAt = f.Time + 200, Skill = SkillCdState.Cooldown };
        f.Tick(200);
        f.Until(Phase.Main);
        Assert.False(f.Combat.WeaponAvailable(first + 14999));
        Assert.True(f.Combat.WeaponAvailable(first + 15000));
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        f.Tick((int)(first + 15000 - f.Time));
        Assert.Equal(Phase.Probe, f.Combat.Current);
    }

    [Fact]
    public void GainBeforeTheChargeDoesNotStartWeaponCooldown()
    {
        var f = new Fight(chargeDelayMs: 600);
        f.Frame = f.Frame with { Bond = 10 };
        f.OpenWithSkill();
        f.Frame = f.Frame with { Increases = 2, Bond = 35, WeaponGainAt = f.Time + 200, Skill = SkillCdState.Cooldown };
        f.Tick(200);
        f.Tick(400);
        f.Until(Phase.RetryNormal);
        Assert.True(f.Combat.WeaponAvailable(f.Time));
    }

    [Fact]
    public void RedInterruptsProbeEvenWhileHoldingTwoKeys()
    {
        var f = new Fight();
        f.ToProbe(80);
        f.Tick();
        f.Tick(200);
        f.Frame = f.Frame with { Red = true, Burst = BurstReadyState.Ready };
        f.Tick();
        Assert.Contains((Button.W, Stroke.Up), f.Sent);
        Assert.Contains((Button.Attack, Stroke.Up), f.Sent);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent[^1]);
    }

    [Fact]
    public void SingleMissingHudFrameDoesNotConfirmBurst()
    {
        var f = new Fight();
        f.OpenWithSkill();
        f.Frame = f.Frame with { Burst = BurstReadyState.Ready, Skill = SkillCdState.Cooldown, Bond = 20, Seconds = 10 };
        f.Tick(100);
        f.Frame = f.Frame with { HudHidden = true, Bond = null, Burst = BurstReadyState.Unknown };
        f.Tick(100);
        Assert.True(f.Combat.Pending);
        f.Tick(150);
        Assert.Equal(Phase.Recover, f.Combat.Current);
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void FailedBurstPreservesPendingAndDoesNotSpam()
    {
        var f = new Fight();
        f.OpenWithSkill();
        f.Frame = f.Frame with { Burst = BurstReadyState.Ready, Skill = SkillCdState.Cooldown, Bond = 20, Seconds = 10 };
        f.Tick(100);
        Assert.True(f.Combat.Pending);
        Assert.Equal(Phase.ConfirmBurst, f.Combat.Current);
        f.Tick(810);
        f.Tick();
        Assert.True(f.Combat.Pending);
        Assert.Single(f.Sent.Where(s => s.Item1 == Button.Burst));
    }

    [Fact]
    public void ProbeIncreaseGoesStraightToSkillAndDoesNotApplyOpeningOption()
    {
        var f = new Fight(true);
        f.ToProbe(80);
        f.Frame = f.Frame with { Increases = 1 };
        Assert.Equal(Checkpoint.None, f.Until(Phase.Skill));
        f.Tick();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        Assert.True(f.Combat.Pending);
        Assert.Equal(Phase.Normal, f.Combat.Current);
    }

    [Fact]
    public void HighOnlyDecreaseInterruptsAndHandsOffBeforeSkill()
    {
        var f = new Fight();
        f.ToProbe(35);
        f.Until(Phase.High);
        f.Frame = f.Frame with { Increases = 1 };
        f.Tick();
        Assert.Equal(Phase.High, f.Combat.Current);
        f.Frame = f.Frame with { Decreases = 1 };
        Assert.Equal(Checkpoint.TargetFound, f.Tick());
        Assert.Equal((Button.A, Stroke.Up), f.Sent[^1]);
        Assert.Equal(Phase.Skill, f.Combat.Current);
        f.Frame = f.Frame with { Skill = SkillCdState.Unknown, Bond = null };
        f.Tick(1500);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent[^1]);
        f.RepeatSkill();
        // check 前 35% 虽然走高契普攻分支，但低于 60% 收契阈值。
        Assert.Equal(Phase.Collect, f.Combat.Current);
        f.Tick();
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent[^1]);
    }

    [Theory]
    [InlineData(80, 0)]
    [InlineData(29.38125, 0)]
    [InlineData(29.375, 3)]
    [InlineData(30, 0)]
    public void MissAlwaysChecksThenImmediatelyRetriesReadySkill(double bond, int expectedDrops)
    {
        var f = new Fight();
        f.ToProbe(bond);
        f.Frame = f.Frame with { Facing = new(0, 0) };
        var gate = new ServantCheckGate(400);
        gate.Request();
        var reason = f.Until(Phase.Main);
        Assert.Equal(Checkpoint.Miss, reason);
        Assert.False(gate.TrySkip(reason, 0, 4));
        Assert.True(gate.Take());
        Assert.Equal(expectedDrops, f.Sent.Count(s => s.Item1 == Button.Drop));
        Assert.Equal(new[] { "开始重击（向前试探）", "开始重击（向后试探）" }, f.Logs);
        f.Tick(1500);
        Assert.Equal(Phase.Probe, f.Combat.Current);
        Assert.DoesNotContain((Button.Skill, Stroke.Press), f.Sent);
    }

    [Theory]
    [InlineData(80, "高契普攻结束未减契")]
    [InlineData(29, "低契索敌失败")]
    public void MissDuringWeaponCooldownChecksAndRetriesWithoutAnotherCharge(double bond, string reason)
    {
        var f = new Fight();
        f.Frame = f.Frame with { Bond = bond - 25 };
        f.OpenWithSkill();
        f.Tick();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown, Bond = bond, Increases = 2,
            WeaponGainAt = f.Time + 100, Facing = new(0, 0) };
        f.Tick(100);
        f.Until(Phase.Main);
        f.Frame = f.Frame with { Skill = SkillCdState.Ready };
        f.Tick(1000);
        var branch = bond == 80 ? Phase.High : Phase.Search;
        Assert.Equal(branch, f.Combat.Current);
        var source = branch;
        Checkpoint check = Checkpoint.None;
        for (int i = 0; i < 1000 && check == Checkpoint.None; i++)
        {
            source = f.Combat.Current;
            check = f.Tick();
        }
        Assert.Equal(Checkpoint.Miss, check);
        Assert.Equal(reason, ServantCheckGate.Describe(check, source));
        f.Tick(1500);
        Assert.Equal(branch, f.Combat.Current);
        Assert.Single(f.Logs.Where(message => message.StartsWith("开始重击")));
    }

    [Theory]
    [InlineData(80)]
    [InlineData(20)]
    public void MissUsesTheNewCooldownReadingInsteadOfAssumingEIsStillReady(double bond)
    {
        var f = new Fight();
        f.ToProbe(bond);
        f.Frame = f.Frame with { Facing = new(0, 0) };
        Assert.Equal(Checkpoint.Miss, f.Until(Phase.Main));
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(1500);
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.DoesNotContain((Button.Skill, Stroke.Press), f.Sent);
    }

    [Fact]
    public void SearchRequiresTwoRealTurnsBeforeHandoff()
    {
        var f = new Fight();
        f.ToProbe(29);
        f.Until(Phase.Search);
        foreach (int angle in new[] { 134, 135, 180 })
        {
            f.Frame = f.Frame with { Facing = new(0, 0), Increases = 1, Decreases = 1 };
            f.Until(Phase.Strike);
            f.Frame = f.Frame with { Facing = new(angle, 0) };
            f.Until(Phase.Evaluate);
            Assert.Equal(angle == 180 ? Checkpoint.TargetFound : Checkpoint.None, f.Tick());
        }
        Assert.Equal(Phase.Skill, f.Combat.Current);
        Assert.DoesNotContain((Button.Skill, Stroke.Press), f.Sent);
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(400);
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent[^1]);
        f.RepeatSkill();
        Assert.Equal(Phase.Collect, f.Combat.Current);
        f.Tick();
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent[^1]);
        Assert.False(ServantSearch.Turned(179, -179, 135));
        var diagonal = ServantSearch.ReverseMove(new(-45, 0));
        Assert.Equal(new[] { Button.S, Button.D }, diagonal.Where(s => s.Stroke == Stroke.Down).Select(s => s.Button));
    }

    [Fact]
    public void ReturnReleasesHeldNormalMovementImmediately()
    {
        var f = new Fight();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        Assert.Equal(Checkpoint.OpeningComplete, f.Until(Phase.Main));
        f.Until(Phase.Normal);
        f.Tick();
        Assert.Equal((Button.A, Stroke.Down), f.Sent.Last());
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        Assert.Equal((Button.A, Stroke.Up), f.Sent.Last());
        Assert.Equal(Checkpoint.None, f.Tick());
        Assert.Equal(Phase.Normal, f.Combat.Current);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(20)]
    public void ProbeMissChecksAfterHighBondOrSearchThenResumesNormalOnCooldown(double bond)
    {
        var f = new Fight();
        f.Frame = f.Frame with { Facing = new(0, 0) };
        f.ToProbe(bond);
        Assert.Equal(Checkpoint.Miss, f.Until(Phase.Main));
        Assert.Equal(bond == 20 ? 5 : 2, f.Sent.Count(s => s == (Button.Attack, Stroke.Down)));
        Assert.Equal(bond == 80 ? 1 : 0, f.Sent.Count(s => s == (Button.A, Stroke.Down)));
        Assert.Equal(bond == 20 ? 3 : 0, f.Sent.Count(s => s.Item1 == Button.Drop));
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Sent.Clear();
        Assert.Equal(Checkpoint.None, f.Tick());
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.Empty(f.Sent);
    }

    [Fact]
    public void ThirdSkillPressCompletesBeforeNormalMovement()
    {
        var f = new Fight();
        f.OpenWithSkill(waitForRepeats: false);
        Assert.Equal(Phase.Normal, f.Combat.Current);
        Assert.Equal(Checkpoint.None, f.Tick(100));
        Assert.Equal(Checkpoint.None, f.Tick(99));
        Assert.Equal(Checkpoint.None, f.Tick(1));
        Assert.Equal(3, f.Sent.Count(s => s == (Button.Skill, Stroke.Press)));
        Assert.DoesNotContain((Button.A, Stroke.Down), f.Sent);
    }

    [Fact]
    public void ReturnReleasesChargeWithoutWaitingForRetry()
    {
        var f = new Fight(true, 600);
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        Assert.Equal(Checkpoint.None, f.Tick(400));
        Assert.Equal((Button.Attack, Stroke.Down), f.Sent.Last());
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        Assert.Equal((Button.Attack, Stroke.Up), f.Sent.Last());
        Assert.Equal(Phase.Main, f.Combat.Current);
    }

    [Fact]
    public void EmergencyDuringRepeatsFinishesSkillThenBursts()
    {
        var f = new Fight();
        f.OpenWithSkill(waitForRepeats: false);
        f.Frame = f.Frame with { Red = true, Burst = BurstReadyState.Ready };
        Assert.Equal(Checkpoint.None, f.Tick(100));
        Assert.Equal(Checkpoint.None, f.Tick(100));
        Assert.Equal(Phase.Emergency, f.Combat.Current);
        Assert.Equal(3, f.Sent.Count(s => s == (Button.Skill, Stroke.Press)));
        Assert.Equal(Checkpoint.None, f.Tick(99));
        Assert.Equal((Button.Skill, Stroke.Press), f.Sent.Last());
        Assert.Equal(Checkpoint.None, f.Tick(1));
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent.Last());
    }

    [Fact]
    public void ReturnInterruptsEmergencyBurstRecovery()
    {
        var f = new Fight();
        f.Frame = f.Frame with { Red = true, Burst = BurstReadyState.Ready };
        f.Tick();
        f.RepeatSkill();
        Assert.Equal(Checkpoint.None, f.Tick(100));
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent.Last());
        f.Frame = f.Frame with { Red = false, Burst = BurstReadyState.Cooldown, Skill = SkillCdState.Cooldown };
        Assert.Equal(Checkpoint.None, f.Tick(100));
        Assert.Equal(Phase.Recover, f.Combat.Current);
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        Assert.Equal(Phase.Main, f.Combat.Current);
        Assert.DoesNotContain((Button.A, Stroke.Down), f.Sent);
    }

    [Fact]
    public void ReturnReleasesFallbackMovementWhenBondIsUnknown()
    {
        var f = new Fight();
        f.Frame = f.Frame with { Bond = null };
        Assert.Equal(Checkpoint.OpeningComplete, f.Until(Phase.Main));
        Assert.Equal(Checkpoint.None, f.Tick());
        Assert.Equal(Checkpoint.None, f.Tick(1500));
        Assert.Equal((Button.A, Stroke.Down), f.Sent.Last());
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        Assert.Equal((Button.A, Stroke.Up), f.Sent.Last());
    }

    [Fact]
    public void ReturnDropsActionAndNeverReopens()
    {
        var f = new Fight();
        f.Tick();
        Assert.Equal(Checkpoint.Returned, f.Combat.Returned());
        Assert.Equal((Button.W, Stroke.Up), f.Sent.Last());
        f.Frame = f.Frame with { Bond = null, Increases = 4 };
        f.Tick(2000);
        Assert.Equal(Phase.Main, f.Combat.Current);
        f.Frame = f.Frame with { Bond = 40 };
        f.Tick();
        Assert.Equal(Phase.Probe, f.Combat.Current);
    }

    [Fact]
    public void PauseReleasesHeldKeysAndResumesRemainingTime()
    {
        var f = new Fight();
        f.Tick();
        f.Combat.Pause(f.Time + 60);
        Assert.Equal((Button.W, Stroke.Up), f.Sent.Last());
        f.Tick(1500);
        Assert.Equal((Button.W, Stroke.Down), f.Sent.Last());
        Assert.Equal(Checkpoint.OpeningComplete, f.Tick(40));
        Assert.Equal(Phase.Main, f.Combat.Current);
    }

    [Fact]
    public void CheckRequestsAreConsumedOnceAndKeepOriginalPostDelayIndependent()
    {
        var gate = new ServantCheckGate(400);
        Assert.False(gate.Take());
        Parallel.For(0, 10, _ => gate.Request());
        int grants = 0;
        Parallel.For(0, 10, _ => { if (gate.Take()) Interlocked.Increment(ref grants); });
        Assert.Equal(1, grants);
        Assert.Equal(400, gate.Earliest(0));
        gate.Started(400);
        Assert.Equal(1900, gate.Earliest(800));
        Assert.Equal(0, new ServantCheckGate(0).Earliest(0));
    }

    [Fact]
    public void CoolingSkillDoesNotCreatePendingAfterEmergency()
    {
        var f = new Fight();
        f.Frame = f.Frame with { Red = true, Skill = SkillCdState.Cooldown, Burst = BurstReadyState.Ready };
        f.Tick();
        f.RepeatSkill();
        f.Tick(100);
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void EmergencyPreemptsPendingLowBondAndClearsOnlyAfterConfirmation()
    {
        var f = new Fight();
        f.OpenWithSkill();
        f.Frame = f.Frame with { Skill = SkillCdState.Cooldown };
        f.Tick(100);
        f.Frame = f.Frame with { Red = true, Bond = 0, Burst = BurstReadyState.Ready, Seconds = 20 };
        f.Tick();
        Assert.True(f.Combat.Pending);
        Assert.Equal(3, f.Sent.Count(s => s.Item1 == Button.Skill));
        Assert.Equal((Button.Burst, Stroke.Press), f.Sent.Last());
        f.Frame = f.Frame with { Burst = BurstReadyState.Cooldown };
        f.Tick(120);
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void PausedProbeDoesNotReenterOrRepressWhileHudUnknown()
    {
        var f = new Fight();
        f.ToProbe(42);
        f.Tick();
        f.Frame = f.Frame with { Bond = null };
        f.Tick(10);
        Assert.Equal((Button.W, Stroke.Up), f.Sent.Last());
        f.Tick(1000);
        Assert.Equal(2, f.Sent.Count(a => a == (Button.W, Stroke.Down)));
        f.Frame = f.Frame with { Bond = 42 };
        f.Tick(10);
        Assert.Equal(Phase.Probe, f.Combat.Current);
        f.Until(Phase.High);
        Assert.Equal(2, f.Sent.Count(a => a == (Button.Attack, Stroke.Down)));
        Assert.Equal(new[] { "开始重击（向前试探）", "开始重击（向后试探）" }, f.Logs);
    }

    [Fact]
    public void FrameIdentityConfirmationExpiryAndRebase()
    {
        var tracker = new ServantObservation();
        ServantFrame Read(long t, double? value) => tracker.Observe(t, value, true, SkillCdState.Unknown, BurstReadyState.Unknown);
        Assert.True(tracker.NewFrame(42));
        Read(0, 0);
        Assert.False(tracker.NewFrame(42));
        Assert.Equal(1, Read(20, 25).Increases);
        Assert.Equal(0, Read(50, 23.5).Decreases);
        Assert.Equal(1, Read(70, 23).Decreases);
        Assert.False(Read(99, 23).Red);
        var stable = Read(100, 23);
        Assert.True(stable.Red);
        Assert.False(stable.Fresh(350));
        Assert.Null(Read(350, null).Bond);
        Assert.Equal(1, Read(380, 100).Increases);
        Read(390, 102);
        var change = Read(400, 102);
        Assert.Equal(2, change.Increases);
        Assert.Equal(100d, change.PreviousBond);
        Assert.Equal(400, change.LastChange);
        tracker.Reset();
        Assert.Null(Read(410, 35).LastChange);
    }

    [Fact]
    public void EmptyHealthAndNoiseAreDistinctFromUnknown()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        Assert.Null(ServantBondDetector.Read(image, false));
        image.Set(1010, 814, new Vec3b(34, 215, 150));
        var pink = new Scalar(140, 144, 255);
        Cv2.Rectangle(image, new Rect(880, 1005, 110, 1), pink, -1);
        Cv2.Rectangle(image, new Rect(830, 1006, 5, 3), pink, -1);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1000, 999, 110, 4), pink, -1);
        Assert.Null(ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1000, 1016, 110, 4), pink, -1);
        Assert.Equal(75d, ServantBondDetector.Read(image, false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAAA")]
    [InlineData("keydown(w),wait(1)")]
    [InlineData("keyup(w)")]
    [InlineData("attack(-1)")]
    [InlineData("w(0.1) e")]
    public void InvalidScriptFallsBackIndividually(string invalid)
    {
        var warnings = new List<string>();
        var steps = ServantScript.Load("开场", invalid, ServantScript.Opening, warnings.Add);
        Assert.Equal(1470, steps.Sum(s => s.Duration));
        Assert.Equal(980, ServantScript.Parse(ServantScript.Normal).Sum(s => s.Duration));
        Assert.Equal(980, ServantScript.Parse(ServantScript.SecondNormal).Sum(s => s.Duration));
        Assert.Equal(250, ServantScript.Load("索敌", "attack(0.2)\ns(0.05)", ServantScript.Search, warnings.Add).Sum(s => s.Duration));
        Assert.Single(warnings);
    }
}
