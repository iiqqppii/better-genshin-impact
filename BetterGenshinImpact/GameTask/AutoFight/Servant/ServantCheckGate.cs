using System;
using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>每个时间片只交出一次 TXT check。跳过的检查不占用真实检查的最小间隔。</summary>
internal sealed class ServantCheckGate(int beforeCheckMs)
{
    private int _pending;
    private long _last = -1500;

    public void Request() => Interlocked.Exchange(ref _pending, 1);
    public bool Take() => Interlocked.Exchange(ref _pending, 0) != 0;
    public bool TrySkip(Checkpoint reason, int? votes, int maxVotes) =>
        reason is not (Checkpoint.Quiet or Checkpoint.None) && votes is >= 0 && votes <= maxVotes && Take();
    public long Earliest(long now) => Math.Max(_last + 1500, now + beforeCheckMs);
    public void Started(long now) => _last = now;
}
