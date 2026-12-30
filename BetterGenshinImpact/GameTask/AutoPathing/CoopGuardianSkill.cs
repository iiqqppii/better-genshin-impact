using System;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Simulator.Extensions;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal static class CoopGuardianSkill
{
    internal static bool UseCurrentAvatar(PathingPartyConfig config, bool isPoint, string? move) =>
        config.GuardianCoopSkillEnabled && isPoint && ContinuousTravelDecisions.GroundMove(move);

    // 沿用生存位的距离和间隔。无效配置只跳过本次技能，不能中断寻路。
    internal static KeyType? GetAction(PathingPartyConfig config, double distance, bool possessed, TimeSpan elapsed)
    {
        if (possessed || !double.IsFinite(distance) || distance <= 10 ||
            !double.TryParse(config.GuardianElementalSkillSecondInterval, out var seconds) ||
            !double.IsFinite(seconds) || seconds < 1 || elapsed.TotalSeconds <= seconds)
            return null;

        return config.GuardianElementalSkillLongPress ? KeyType.Hold : KeyType.KeyPress;
    }
}
