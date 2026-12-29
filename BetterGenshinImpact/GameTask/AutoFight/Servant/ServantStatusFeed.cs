using System;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal sealed record ServantStatus(bool? Active, SkillCdState Skill = SkillCdState.Unknown,
    BurstReadyState Burst = BurstReadyState.Unknown, double? Seconds = null, long? SampledAt = null);

/// <summary>契量线程交出已读完的截图。技能线程一次只处理一张，忙时不排队。</summary>
internal sealed class ServantStatusFeed<TFrame>(ServantStatusSampler<TFrame> sampler, bool checkAvatar,
    ServantWorker worker, long startedAt, Action<Exception> report) where TFrame : class, IDisposable
{
    private readonly object _gate = new();
    private int _generation;
    private long _next;
    private volatile ServantStatus _latest = new(checkAvatar ? null : true);
    private Task _pending = Task.CompletedTask;

    public ServantStatus Latest => _latest;
    public bool WaitingForAvatar(long now) => _latest.Active == false && now < _next;

    public ServantStatus StatusAt(long now)
    {
        var status = _latest;
        // 推理落后整轮时，旧的 E/Q 就绪和秒数不能随新契量帧不断续期。
        return now - status.SampledAt >= 2 * ServantStatusSampler<TFrame>.IntervalMs
            ? new ServantStatus(status.Active) : status;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _generation++;
            _latest = new(checkAvatar ? null : true);
        }
    }

    // 成功后由技能线程释放截图。只有契量线程调用 TrySubmit 和 Drain。
    public bool TrySubmit(long now, TFrame frame, double? bond, bool readCooldown, bool fast)
    {
        if (now < _next || !_pending.IsCompleted) return false;
        _pending.GetAwaiter().GetResult();
        _next = now + ServantStatusSampler<TFrame>.IntervalMs;
        int generation = _generation;
        bool allowOcr = readCooldown && now - startedAt >= 1000;
        _pending = worker.Run(() =>
        {
            using (frame)
            {
                try
                {
                    sampler.Sample(now, frame, bond, allowOcr, fast, active =>
                    {
                        // 确认仆人在场后即可普攻，首帧无需等待模型推理。
                        lock (_gate)
                            if (generation == _generation && _latest.Active != active)
                                _latest = new(active);
                    });
                    lock (_gate)
                        if (generation == _generation)
                            _latest = new(sampler.Active, sampler.Skill, sampler.Burst, sampler.Seconds, sampler.SampledAt);
                }
                catch (Exception ex)
                {
                    lock (_gate)
                        if (generation == _generation) _latest = new(checkAvatar ? null : true);
                    report(ex);
                }
            }
        });
        return true;
    }

    public void Drain() => _pending.GetAwaiter().GetResult();
}
