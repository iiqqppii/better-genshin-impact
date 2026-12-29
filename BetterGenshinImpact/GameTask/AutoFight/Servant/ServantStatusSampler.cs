using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

// 出战角色、E/Q 分类和 E 秒数共用同一帧、同一时钟。契量和红血仍逐帧采样。
internal sealed class ServantStatusSampler<TFrame>(Func<TFrame, bool>? isActive,
    Func<TFrame, SkillCdState> readSkill, Func<TFrame, BurstReadyState> readBurst,
    Func<TFrame, double> readSeconds)
{
    internal const int IntervalMs = 500;
    private long _next;
    private bool? _active;

    public bool Active => isActive == null || _active == true;
    public SkillCdState Skill { get; private set; } = SkillCdState.Unknown;
    public BurstReadyState Burst { get; private set; } = BurstReadyState.Unknown;
    public double? Seconds { get; private set; }
    public long? SampledAt { get; private set; }

    // 明确不在场时，下一次检查前连截图也可省去。主界面隐藏时仍需检测 Q 动画。
    public bool WaitingForAvatar(long now) => _active == false && now < _next;

    public void Reset()
    {
        // 换人、回点、界面遮挡立即丢弃旧值，不提前下一次识别。
        _active = null;
        Skill = SkillCdState.Unknown;
        Burst = BurstReadyState.Unknown;
        Seconds = null;
        SampledAt = null;
    }

    public void Sample(long now, TFrame frame, double? bond, bool readCooldown, bool fast,
        Action<bool>? avatarChecked = null)
    {
        if (now < _next) return;
        _next = now + IntervalMs;
        Reset();
        _active = isActive?.Invoke(frame) ?? true;
        avatarChecked?.Invoke(Active);
        if (!Active) return;

        SampledAt = now;
        Burst = readBurst(frame);
        Skill = readSkill(frame);
        // 仅低契 Q 与 E 冷却重置确认需要秒数，不读取 Q 的冷却数字。
        if (Skill == SkillCdState.Cooldown && readCooldown &&
            (ServantBondDetector.IsLow(bond) && Burst == BurstReadyState.Ready || fast))
        {
            double seconds = readSeconds(frame);
            if (seconds is > 0 and <= 30) Seconds = seconds;
        }
    }
}
