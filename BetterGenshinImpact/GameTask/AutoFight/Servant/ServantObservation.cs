using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal readonly record struct Facing(double Arrow, double Camera);

internal sealed record ServantFrame(long Time, double? Bond, int Increases, int Decreases,
    bool Red, SkillCdState Skill, BurstReadyState Burst, double? Seconds = null,
    Facing? Facing = null, bool HudHidden = false, double? PreviousBond = null,
    long? LastChange = null, long? QuietThrough = null, long? SkillsAt = null,
    long? WeaponGainAt = null)
{
    public bool Fresh(long now) => now - Time < 250;

    // 区间左端也必须在本段连续普攻内，不能把前一分支的静止时间带进来。
    public bool QuietDuring(long normalSince) => QuietThrough - normalSince >= ServantObservation.QuietMs;
}

// 全程仅由采样线程推进。动作切换只读取快照，不能清掉上一个动作末帧的变化候选。
internal sealed class ServantObservation
{
    public const int QuietMs = 1500;
    private long? _redSince;
    private long? _lastIdentity;
    private long? _lastValid;
    private double? _stable;
    private double? _previous;
    private long? _lastChange;
    private long? _weaponGainAt;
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
        _stable = _previous = null;
        _candidate = 0;
        _lastValid = _redSince = _lastChange = _stableSince = _quietThrough = _weaponGainAt = null;
        // 增减计数单调递增。丢失基准后第一帧只建基准，不能把换人当成一次增减。
    }

    public ServantFrame Observe(long now, double? bond, bool red, SkillCdState skill, BurstReadyState burst,
        double? seconds = null, Facing? facing = null, long? skillsAt = null)
    {
        if (now - _lastValid >= 250) Reset();
        _redSince = red ? _redSince ?? now : null;
        if (bond is { } value)
        {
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

            // 保存最近已证实的静止区间终点。即便之后又变化，战斗线程也不会漏掉这次检查。
            if (now - _stableSince >= QuietMs) _quietThrough = now;
        }
        else
        {
            _candidate = 0;
            _stableSince = null; // 无效帧不证明契量没变。
        }

        return new(now, _stable, _increases, _decreases, now - _redSince >= 100, skill, burst, seconds, facing,
            PreviousBond: _previous, LastChange: _lastChange, QuietThrough: _quietThrough, SkillsAt: skillsAt,
            WeaponGainAt: _weaponGainAt);
    }
}
