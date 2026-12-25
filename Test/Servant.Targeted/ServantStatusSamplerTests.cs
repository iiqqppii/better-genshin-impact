using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using Xunit;

namespace ServantTargeted;

public class ServantStatusSamplerTests
{
    [Fact]
    public void StatusReadsShareOneFrameEvery500MsEvenDuringFastSampling()
    {
        List<int> avatars = [], skills = [], bursts = [], cooldowns = [];
        var sampler = new ServantStatusSampler<int>(
            t => { avatars.Add(t); return true; },
            t => { skills.Add(t); return SkillCdState.Cooldown; },
            t => { bursts.Add(t); return BurstReadyState.Ready; },
            t => { cooldowns.Add(t); return 10; });

        for (int t = 0; t < 2000; t += 10)
        {
            sampler.Sample(t, t, 25, true, true);
            Assert.True(sampler.Active);
            Assert.Equal(10d, sampler.Seconds);
            Assert.Equal(t / 500 * 500, sampler.SampledAt);
        }
        Assert.Equal(new[] { 0, 500, 1000, 1500 }, avatars);
        Assert.Equal(avatars, skills);
        Assert.Equal(avatars, bursts);
        Assert.Equal(avatars, cooldowns);
    }

    [Fact]
    public void SwitchingAwayDropsAllReadingsAndWaitsForNextPoll()
    {
        List<int> skills = [];
        var sampler = new ServantStatusSampler<int>(t => t != 500,
            t => { skills.Add(t); return SkillCdState.Cooldown; },
            _ => BurstReadyState.Ready, _ => 6);
        sampler.Sample(0, 0, 20, true, false);
        Assert.Equal(6d, sampler.Seconds);
        sampler.Sample(500, 500, 20, true, false);
        Assert.False(sampler.Active);
        Assert.Null(sampler.Seconds);
        Assert.Equal(SkillCdState.Unknown, sampler.Skill);
        Assert.Equal(BurstReadyState.Unknown, sampler.Burst);
        Assert.True(sampler.WaitingForAvatar(999));
        sampler.Sample(999, 999, 20, true, false);
        Assert.False(sampler.Active);
        Assert.False(sampler.WaitingForAvatar(1000));
        sampler.Sample(1000, 1000, 20, true, false);
        Assert.True(sampler.Active);
        Assert.Equal(new[] { 0, 1000 }, skills);
    }

    [Fact]
    public void DisabledAvatarCheckStillReadsSkillsAndOnlyNecessaryCooldowns()
    {
        List<int> reads = [];
        var sampler = new ServantStatusSampler<int>(null,
            t => t == 1500 ? SkillCdState.Ready : SkillCdState.Cooldown,
            _ => BurstReadyState.Ready, t => { reads.Add(t); return t == 2000 ? 0 : 7; });
        sampler.Sample(0, 0, 80, true, false);
        Assert.True(sampler.Active);
        Assert.Null(sampler.Seconds);
        sampler.Sample(500, 500, 80, true, true);
        Assert.Equal(7d, sampler.Seconds);
        sampler.Sample(1000, 1000, 20, false, false);
        Assert.Null(sampler.Seconds);
        sampler.Sample(1500, 1500, 20, true, false);
        Assert.Equal(SkillCdState.Ready, sampler.Skill);
        sampler.Sample(2000, 2000, 20, true, false);
        Assert.Null(sampler.Seconds);
        Assert.Equal(new[] { 500, 2000 }, reads);
    }

    [Fact]
    public void InvalidatingOrFailingDoesNotReuseAReadyStateOrPollEarly()
    {
        var sampler = new ServantStatusSampler<int>(_ => true,
            t => t == 500 ? throw new InvalidOperationException() : SkillCdState.Ready,
            _ => BurstReadyState.Ready, _ => 10);
        sampler.Sample(0, 0, 80, true, false);
        sampler.Reset();
        sampler.Sample(499, 499, 80, true, false);
        Assert.False(sampler.Active);
        Assert.Equal(BurstReadyState.Unknown, sampler.Burst);
        Assert.Throws<InvalidOperationException>(() => sampler.Sample(500, 500, 80, true, false));
        sampler.Sample(600, 600, 80, true, false);
        Assert.Equal(SkillCdState.Unknown, sampler.Skill);
        sampler.Sample(1000, 1000, 80, true, false);
        Assert.Equal(SkillCdState.Ready, sampler.Skill);
    }
}
