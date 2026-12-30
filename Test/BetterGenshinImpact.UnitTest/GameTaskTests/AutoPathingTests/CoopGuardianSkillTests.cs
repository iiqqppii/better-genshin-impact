using System.Globalization;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class CoopGuardianSkillTests
{
    private static PathingPartyConfig Settings() => new()
    {
        GuardianCoopSkillEnabled = true,
        GuardianElementalSkillSecondInterval = 2.5.ToString(CultureInfo.CurrentCulture)
    };

    [Fact]
    public void ExistingConfigDefaultsOffAndKeepsGuardianSlotWhenToggled()
    {
        var config = JsonSerializer.Deserialize<PathingPartyConfig>("{}")!;
        config.GuardianAvatarIndex = "3";
        Assert.False(config.GuardianCoopSkillEnabled);
        Assert.False(CoopGuardianSkill.UseCurrentAvatar(config, true, "walk"));

        config.GuardianCoopSkillEnabled = true;
        var copy = JsonSerializer.Deserialize<PathingPartyConfig>(JsonSerializer.Serialize(config))!.CloneForSoloTask();
        Assert.True(CoopGuardianSkill.UseCurrentAvatar(copy, true, "run"));
        copy.GuardianCoopSkillEnabled = false;
        Assert.False(CoopGuardianSkill.UseCurrentAvatar(copy, true, "dash"));
        Assert.Equal("3", copy.GuardianAvatarIndex);
    }

    [Theory]
    [InlineData("walk", true)]
    [InlineData("run", true)]
    [InlineData("dash", true)]
    [InlineData("fly", false)]
    [InlineData("jump", false)]
    [InlineData("climb", false)]
    [InlineData("swim", false)]
    [InlineData(null, false)]
    public void OnlyGroundRouteMovementCanUseCurrentAvatar(string? move, bool expected)
    {
        var config = Settings();
        Assert.Empty(config.GuardianAvatarIndex);
        Assert.Equal(expected, CoopGuardianSkill.UseCurrentAvatar(config, true, move));
        Assert.False(CoopGuardianSkill.UseCurrentAvatar(config, false, move));
    }

    [Fact]
    public void UsesExistingDistanceIntervalAndPressTypeWithoutAvatarSlot()
    {
        var config = Settings();
        KeyType? Action(double distance, int elapsedMs, bool possessed = false) =>
            CoopGuardianSkill.GetAction(config, distance, possessed, TimeSpan.FromMilliseconds(elapsedMs));

        Assert.Null(Action(10, 3000));
        Assert.Null(Action(double.NaN, 3000));
        Assert.Null(Action(15, 3000, possessed: true));
        Assert.Null(Action(15, 2499));
        Assert.Null(Action(15, 2500));
        Assert.Equal(KeyType.KeyPress, Action(10.01, 2501));
        config.GuardianElementalSkillLongPress = true;
        Assert.Equal(KeyType.Hold, Action(15, 2501));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("NaN")]
    public void InvalidIntervalNeverPresses(string interval)
    {
        var config = Settings();
        config.GuardianElementalSkillSecondInterval = interval;
        Assert.Null(CoopGuardianSkill.GetAction(config, 50, false, TimeSpan.MaxValue));
    }
}
