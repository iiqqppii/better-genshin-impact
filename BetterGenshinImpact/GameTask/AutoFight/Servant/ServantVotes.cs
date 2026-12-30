using System;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>仅战斗线程读取结果。每场独立，最多一个在途查询，交接 check 时不等待网络。</summary>
internal sealed class ServantVotes(Func<bool> enabled, Func<Task<(int Count, bool Terminal)?>> query,
    ServantFightEnd? fightEnd = null)
{
    private const int IntervalMs = 500;
    private Task<(int Count, bool Terminal)?>? _pending;
    private long _started = -IntervalMs;
    private long _sampledAt;
    private int? _count;
    public bool Finished { get; private set; }

    public void Poll(long now)
    {
        if (Finished) return;
        if (_pending is { IsCompleted: true } response)
        {
            _pending = null;
            var result = enabled() ? response.GetAwaiter().GetResult() : null;
            Finished = result?.Terminal == true;
            _count = result?.Count;
            _sampledAt = _started;
        }
        if (Finished || _pending != null || now - _started < IntervalMs || !enabled()) return;
        _started = now;
        _pending = fightEnd == null ? query() : QueryAndCheckEndAsync(fightEnd);
    }

    // 在途查询可能在等待 check 或超距回点时返回，此时不会再有普攻 tick 来消费终态。
    private async Task<(int Count, bool Terminal)?> QueryAndCheckEndAsync(ServantFightEnd end)
    {
        var result = await query().ConfigureAwait(false);
        if (result?.Terminal == true && enabled()) end.TryFinish(teamConfirmed: true);
        return result;
    }

    public int? CountAt(long now) =>
        !Finished && now - _sampledAt < 2 * IntervalMs && enabled() ? _count : null;
}
