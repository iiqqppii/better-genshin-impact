using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal readonly record struct Facing(double Arrow, double Camera);

internal sealed record ServantFrame(long Time, double? Bond, int Increases, int Decreases,
    bool Red, SkillCdState Skill, BurstReadyState Burst, double? Seconds = null,
    Facing? Facing = null, bool HudHidden = false, double? PreviousBond = null,
    long? LastChange = null, long? QuietThrough = null, long? SkillsAt = null,
    long? WeaponGainAt = null, long? FullBondAt = null, double? SampledBond = null)
{
    public bool Fresh(long now) => now - Time < 250;

    public bool IsLowBond => ServantBondDetector.IsLow(SampledBond ?? Bond);

    // 优先用实际满契的采样时间。稳定值可能因防抖停在 200%，按键时已不满。
    public bool FullBondSince(long since) =>
        FullBondAt is { } full ? full == Time || full >= since : Bond >= 200;

    // 区间左端也必须在本段连续普攻内，不能把前一分支的静止时间带进来。
    public bool QuietDuring(long normalSince) => QuietThrough - normalSince >= ServantObservation.QuietMs;
}

// 全程仅由采样线程推进。动作切换只读取快照，不能清掉上一个动作末帧的变化候选。
internal sealed class ServantObservation
{
    public const int QuietMs = 1500;
    public const int WeaponWindowMs = 1000;
    private long? _redSince;
    private long? _lastIdentity;
    private long? _lastValid;
    private double? _stable;
    private double? _sampledBond;
    private double? _previous;
    private long? _lastChange;
    private long? _weaponGainAt;
    private long? _fullBondAt;
    private double? _beforeGap;
    private long? _stableSince;
    private long? _quietThrough;
    private int _candidate;
    private int _increases;
    private int _decreases;

    public bool Confirming => _candidate != 0;

    public bool NewFrame(long? identity)
    {
        if (identity.HasValue && _lastIdentity == identity) return false;
        _lastIdentity = identity;
        return true;
    }

    public void Reset()
    {
        // 切人、离开主界面和回点时，专武也不能跨角色或跨场景比较。
        _beforeGap = null;
        _lastValid = _weaponGainAt = _fullBondAt = null;
        ClearBaseline();
    }

    private void ClearBaseline()
    {
        _stable = _sampledBond = _previous = null;
        _candidate = 0;
        _redSince = _lastChange = _stableSince = _quietThrough = null;
        // 增减计数单调递增。丢失基准后第一帧只建基准，不能把换人当成一次增减。
    }

    public ServantFrame Observe(long now, double? bond, bool red, SkillCdState skill, BurstReadyState burst,
        double? seconds = null, Facing? facing = null, long? skillsAt = null)
    {
        if (_stable.HasValue && now - _lastValid >= 250)
        {
            _beforeGap = _stable;
            ClearBaseline();
        }
        _redSince = red ? _redSince ?? now : null;
        // 只有图标时立即按 1% 行动。短暂遮挡不能把上次实测值变成一次减契，恢复时也不能凭空触发专武。
        bool iconOnly = bond == ServantBondDetector.IconOnlyBond;
        if (bond is { } value && !(iconOnly && _stable > ServantBondDetector.IconOnlyBond))
        {
            // 专武只记未满到满的第一帧，哪怕只涨了 1%。E 收契仍需每一帧的满契时间。
            if (value >= 200)
            {
                if (_lastValid is { } last && _fullBondAt != last && now - last <= WeaponWindowMs)
                    _weaponGainAt = now;
                _fullBondAt = now;
            }
            // 特效遮住契条时，只为 25% 专武增契保留短时基准。普通增减和静止计时仍重新开始。
            else if (now - _lastValid <= WeaponWindowMs && value - _beforeGap is >= 20 and <= 30)
                _weaponGainAt = now;
            _beforeGap = null;
            _lastValid = now;
            _stable ??= value;
            _stableSince ??= now;
            double delta = value - _stable.Value;
            int direction = Math.Abs(delta) >= 1.5 ? Math.Sign(delta) : 0;
            if (delta >= 20 || direction != 0 && direction == _candidate)
            {
                if (delta > 0) _increases++;
                else _decreases++;
                // 保留符合专武幅度的那次增契，避免第二段重击或随后的减契覆盖它。
                if (delta is >= 20 and <= 30 or > 150) _weaponGainAt = now;
                _previous = _stable;
                _stable = value;
                _lastChange = _stableSince = now;
                _candidate = 0;
            }
            else _candidate = direction;

            // 38px 到 37px 不够一次有效减契，但已跨过低契分界。短暂遮挡时保留最近确认的读数。
            if (!Confirming)
            {
                _sampledBond = value;
                // 零契和图标兜底之间的差值小于防抖阈值。切换读数，不产生增减事件。
                if (iconOnly || _stable == ServantBondDetector.IconOnlyBond) _stable = value;
            }

            // 保存最近已证实的静止区间终点。即便之后又变化，战斗线程也不会漏掉这次检查。
            if (now - _stableSince >= QuietMs) _quietThrough = now;
        }
        else
        {
            _candidate = 0;
            _stableSince = null; // 无效帧不证明契量没变。
        }

        return new(now, iconOnly ? bond : _stable, _increases, _decreases, now - _redSince >= 100, skill, burst, seconds, facing,
            PreviousBond: _previous, LastChange: _lastChange, QuietThrough: _quietThrough, SkillsAt: skillsAt,
            WeaponGainAt: _weaponGainAt, FullBondAt: _fullBondAt, SampledBond: iconOnly ? bond : _sampledBond);
    }
}
