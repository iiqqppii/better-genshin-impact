using System;
using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>每个时间片只交出一次 TXT check。间隔不足时等到可执行时刻，不能跳过检查直接续放 E。</summary>
internal sealed class ServantCheckGate(int beforeCheckMs)
{
    private int _pending;
    private long _last = -1500;

    public void Request() => Interlocked.Exchange(ref _pending, 1);
    public bool Take() => Interlocked.Exchange(ref _pending, 0) != 0;
    public long Earliest(long now) => Math.Max(_last + 1500, now + beforeCheckMs);
    public void Started(long now) => _last = now;
}
