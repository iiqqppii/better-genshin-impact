using System;
using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>仅联机配置组实际匹配仆人特化时创建。只取消本场战斗，不取消后续回点使用的路线令牌。</summary>
internal sealed class ServantFightEnd(CancellationTokenSource combat, bool requiresVote)
{
    private int _confirmed;
    public bool Confirmed => Volatile.Read(ref _confirmed) != 0;

    public bool TryFinish(bool teamConfirmed)
    {
        if (requiresVote && !teamConfirmed) return Confirmed;
        if (Interlocked.Exchange(ref _confirmed, 1) == 0)
        {
            try { combat.Cancel(); }
            catch (ObjectDisposedException) { /* 旧场次在途的查询刚返回。 */ }
        }
        return true;
    }
}
