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
    // 高契普攻未减契、低契索敌失败共用 Miss。它们和 Quiet 一样必须留给实际检查。
    public bool TrySkip(Checkpoint reason, int? votes, int maxVotes) =>
        reason is (Checkpoint.OpeningComplete or Checkpoint.OpeningHit or Checkpoint.TargetFound
            or Checkpoint.Returned or Checkpoint.BondUnavailable) && votes is >= 0 && votes <= maxVotes && Take();

    public static string Describe(Checkpoint reason, Phase from) => reason switch
    {
        Checkpoint.OpeningComplete => "开场普攻结束",
        Checkpoint.OpeningHit => "开场契量变化，E 已就绪",
        Checkpoint.TargetFound when from == Phase.High => "高契普攻已减契",
        Checkpoint.TargetFound => "低契索敌成功",
        Checkpoint.Miss when from == Phase.High => "高契普攻结束未减契",
        Checkpoint.Miss => "低契索敌失败",
        Checkpoint.Quiet => "普攻连续 1.5 秒无契量变化",
        Checkpoint.Returned => "返回战斗点",
        Checkpoint.BondUnavailable => "契量读数不可用",
        _ => "战斗脚本"
    };

    public long Earliest(long now) => Math.Max(_last + 1500, now + beforeCheckMs);
    public void Started(long now) => _last = now;
}
