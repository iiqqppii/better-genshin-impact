using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using OpenCvSharp;
using Xunit;

namespace ServantTargeted;

public class ServantRestartTests
{
    [Fact]
    public void ExtraEdgePixelDoesNotInvalidateRemainingBond()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        var pink = new Scalar(138, 140, 255);
        Cv2.Rectangle(image, new Rect(1000, 999, 110, 4), pink, -1);
        Cv2.Rectangle(image, new Rect(1000, 1016, 110, 4), pink, -1);
        image.Set(1003, 1050, new Vec3b(138, 140, 255));
        Assert.Equal(75d, ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void SecondFightCanOpenWithUnreadableBondAndRecoverWithoutEmptyBondBurst()
    {
        var options = new AutoFightConfig().CreateServantOptions(Assert.Fail);
        foreach (double? bond in new double?[] { 0, null })
        {
            var keys = new List<(Button, Stroke)>();
            var combat = new ServantCombat(options, (b, s) => keys.Add((b, s)));
            var tracker = new ServantObservation();
            long now = 0;
            Checkpoint Tick(double? value)
            {
                now += 10;
                return combat.Tick(now, tracker.Observe(now, value, false,
                    SkillCdState.Cooldown, BurstReadyState.Ready, 12));
            }
            if (bond == 0)
            {
                Assert.Equal(Checkpoint.None, Tick(bond));
                Assert.Equal((Button.Burst, Stroke.Press), Assert.Single(keys));
                continue;
            }
            Checkpoint result = Checkpoint.None;
            while (now < 2000 && result == Checkpoint.None) result = Tick(bond);
            Assert.Equal(Checkpoint.OpeningComplete, result);
            Assert.Equal(3, keys.Count(k => k == (Button.Attack, Stroke.Down)));
            if (bond == null)
            {
                do { result = Tick(null); } while (now < 6000 && result == Checkpoint.None);
                Assert.Equal(Checkpoint.BondUnavailable, result);
                // 三次开场普攻加一个两段单元，读不到契量仍需在这套结束时交接。
                Assert.Equal(5, keys.Count(k => k == (Button.Attack, Stroke.Down)));
                Assert.Equal(5, keys.Count(k => k == (Button.Attack, Stroke.Up)));
                Assert.DoesNotContain(keys, k => k.Item1 is Button.Skill or Button.Burst);
                while (now < 9000 && !keys.Contains((Button.Burst, Stroke.Press))) Tick(20);
                Assert.Contains((Button.Burst, Stroke.Press), keys);
            }
        }
    }

    [Theory]
    [InlineData(SkillCdState.Unknown)]
    [InlineData(SkillCdState.Cooldown)]
    [InlineData(SkillCdState.Ready)]
    public void OpeningHitSendsSkillOnFirstActiveFrameRegardlessOfNewClassification(SkillCdState skill)
    {
        var keys = new List<(Button, Stroke)>();
        var combat = new ServantCombat(new AutoFightConfig().CreateServantOptions(Assert.Fail),
            (b, s) => keys.Add((b, s)));
        var start = new ServantFrame(0, 80, 0, 0, false, SkillCdState.Ready, BurstReadyState.Unknown);
        combat.Tick(0, start);
        Assert.Equal(Checkpoint.OpeningHit, combat.Tick(100, start with { Time = 100, Bond = 75, Decreases = 1 }));
        keys.Clear();
        var frame = start with { Time = 800, Bond = 75, Decreases = 1, Skill = skill, SkillsAt = 800 };
        combat.Tick(200, null);
        combat.Tick(500, frame with { Time = 500, HudHidden = true, Bond = null });
        Assert.Empty(keys);
        combat.Tick(800, frame);
        Assert.Equal((Button.Skill, Stroke.Press), Assert.Single(keys));
        Assert.Equal(Phase.Normal, combat.Current);
        combat.Tick(805, frame);
        Assert.Single(keys);
        combat.Tick(950, frame with { Time = 950 });
        Assert.Equal((Button.Skill, Stroke.Press), keys[1]);
        // 第二按延迟到 950ms，第三按仍要留足 100ms，不能追赶原定时间。
        combat.Tick(1049, frame with { Time = 1049 });
        Assert.Equal(2, keys.Count);
        combat.Tick(1050, frame with { Time = 1050 });
        Assert.Equal((Button.Skill, Stroke.Press), keys[2]);
        combat.Tick(1055, frame with { Time = 1055 });
        Assert.Equal((Button.Attack, Stroke.Down), keys[3]);
        Assert.False(combat.Pending);
        combat.Tick(1300, frame with { Time = 1300, SkillsAt = 1300, Skill = SkillCdState.Cooldown });
        Assert.True(combat.Pending);
        Assert.Equal(3, keys.Count(key => key.Item1 == Button.Skill));
    }

    [Fact]
    public void HiddenHudAndStaleFramesNeverStartAnAttack()
    {
        var combat = new ServantCombat(new AutoFightConfig().CreateServantOptions(Assert.Fail),
            (_, _) => Assert.Fail("无可靠出战画面时发送了按键"));
        var frame = new ServantFrame(0, null, 0, 0, false, SkillCdState.Unknown, BurstReadyState.Unknown);
        for (int t = 0; t <= 5000; t += 20)
        {
            combat.Tick(t, frame with { Time = t, HudHidden = true });
            combat.Tick(t, frame with { Time = t - 250 });
            combat.Tick(t, null);
        }
        Assert.Equal(Phase.Opening, combat.Current);
    }
}
