using System;

namespace BetterGenshinImpact.GameTask.AutoFight;

/// <summary>
/// 由采样线程独占。契量单位为生命上限的百分点，时间来自单调时钟。
/// 动作开始时保存两个计数器，结束时分别比较，保留先增后减的命中证据。
/// </summary>
internal sealed class ArlecchinoBondTracker
{
    private const double Change = 1.5;
    private const double FastIncrease = 20;
    private const int MaxGapMs = 250;

    private long? _lastFrameId;
    private long _lastValidAt;
    private double? _baseline;
    private double? _candidate;

    public double? Stable { get; private set; }
    public bool HasCandidate => _candidate.HasValue;
    public long LastChangedAt { get; private set; }
    public long LastIncreaseAt { get; private set; }
    public long Increases { get; private set; }
    public long Decreases { get; private set; }

    public void Observe(double? value, long nowMs, long? frameId)
    {
        if (frameId.HasValue && frameId == _lastFrameId) return;
        _lastFrameId = frameId;

        if (value is not (>= 0 and <= 200))
        {
            Stable = _candidate = null;
            return;
        }

        // 短暂漏帧保留比较基准；Q 动画等长时间遮挡后不能跨画面推断契变化。
        if (nowMs - _lastValidAt > MaxGapMs)
            Stable = _baseline = _candidate = null;
        _lastValidAt = nowMs;

        var sample = value.Value;
        if (_baseline is not double baseline)
        {
            if (_candidate is not double first || Math.Abs(sample - first) >= Change)
            {
                _candidate = sample;
                return;
            }

            Stable = _baseline = sample;
            _candidate = null;
            LastChangedAt = nowMs;
            return;
        }

        var delta = sample - baseline;
        if (Math.Abs(delta) < Change)
        {
            // 保持原基准，连续的小幅变化可以累积到判定阈值。
            Stable = baseline;
            _candidate = null;
            return;
        }

        var confirmed = sample;
        if (delta < FastIncrease)
        {
            if (_candidate is not double prior || Math.Sign(prior - baseline) != Math.Sign(delta))
            {
                _candidate = sample;
                return;
            }

            // 两帧同向但差距较大时，只确认两帧都已达到的幅度。第二帧若跳得过远，
            // 多出的部分仍需下一帧佐证，避免一次漏识别随后被判成大幅增契。
            if (Math.Abs(sample - prior) >= Change)
                confirmed = delta > 0 ? Math.Min(sample, prior) : Math.Max(sample, prior);
        }

        Stable = _baseline = confirmed;
        _candidate = confirmed != sample ? sample : null;
        if (delta > 0)
        {
            LastIncreaseAt = nowMs;
            Increases++;
        }
        else Decreases++;
        LastChangedAt = nowMs;
    }
}
