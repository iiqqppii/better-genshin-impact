using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal readonly record struct Facing(double Arrow, double Camera);

internal sealed record ServantFrame(long Time, double? Bond, int Increases, int Decreases,
    bool Red, SkillCdState Skill, BurstReadyState Burst, double? Seconds = null,
    Facing? Facing = null, bool HudHidden = false)
{
    public bool Fresh(long now) => now - Time < 250;
}

// 从原版 ArlecchinoAutoEqState 的持续确认逻辑独立演化。只有采样线程写入。
internal sealed class ServantObservation
{
    private long? _redSince;
    private long? _lastIdentity;
    private long? _lastValid;
    private double? _stable;
    private int _candidate;
    private int _increases;
    private int _decreases;

    public long? LastChange { get; private set; }
    public bool Confirming => _candidate != 0;

    public bool NewFrame(long? identity)
    {
        if (identity.HasValue && _lastIdentity == identity) return false;
        _lastIdentity = identity;
        return true;
    }

    public void TrackFrom(double? baseline)
    {
        _stable = baseline;
        _candidate = 0;
        LastChange = null;
    }

    public void Reset()
    {
        TrackFrom(null);
        _lastValid = _redSince = null;
    }

    public ServantFrame Observe(long now, double? bond, bool red, SkillCdState skill, BurstReadyState burst,
        double? seconds = null, Facing? facing = null)
    {
        if (now - _lastValid >= 250) Reset();
        _redSince = red ? _redSince ?? now : null;
        if (bond is { } value)
        {
            _lastValid = now;
            _stable ??= value;
            double delta = value - _stable.Value;
            int direction = Math.Abs(delta) >= 1.5 ? Math.Sign(delta) : 0;
            if (delta >= 20 || direction != 0 && direction == _candidate)
            {
                if (delta > 0) _increases++;
                else _decreases++;
                _stable = value;
                LastChange = now;
                _candidate = 0;
            }
            else _candidate = direction;
        }
        else _candidate = 0;

        return new(now, _stable, _increases, _decreases, now - _redSince >= 100, skill, burst, seconds, facing);
    }

    // 单行高光和孤立的短段不计。以有效列的截面高度估计宽度，保留边缘列的部分面积。
    internal static double Measure(ReadOnlySpan<int> heights)
    {
        double width = 0;
        for (int i = 0; i < heights.Length;)
        {
            if (heights[i] < 2) { i++; continue; }
            int start = i, area = 0, height = 0;
            while (i < heights.Length && heights[i] >= 2)
            {
                area += heights[i];
                height = Math.Max(height, heights[i++]);
            }
            if (i - start >= 6) width += (double)area / height;
        }
        return Math.Min(200, width * 200 / 220);
    }
}
