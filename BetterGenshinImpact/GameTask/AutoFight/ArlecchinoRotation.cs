using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using static BetterGenshinImpact.Core.Simulator.Extensions.GIActions;

namespace BetterGenshinImpact.GameTask.AutoFight;

// 时间全部使用单调时钟（毫秒）。动作开始时记下两个计数，check 遮挡 HUD 也不会丢失之前的变化。
internal readonly record struct ArlecchinoReading(
    double? Bond, long Increases, long Decreases, long ChangedAt, bool Red,
    SkillCdState Skill, long SkillAt, double? Cooldown, bool QReady, long BurstAt)
{
    public long IncreasedAt { get; init; }
    public long StableFrameAt { get; init; }
    public bool HudHidden { get; init; }
    public bool ChangedSince(ArlecchinoReading start) =>
        Increases != start.Increases || Decreases != start.Decreases;
}

internal interface IArlecchinoCombat
{
    long Now { get; }
    bool Stopped { get; }
    bool Fast { set; }
    ArlecchinoReading Read();
    void Input(GIActions action, KeyType type);
    void WaitForUpdate(int milliseconds);
    bool CheckFinished();
}

// 同一场战斗的多个 attack 段共用，切换角色后不沿用旧截图。
internal sealed class ArlecchinoFightState
{
    // 一场战斗只有一个回点循环。先通知攻击单元退出，等所有 Hold 的 finally 松键后才接管移动。
    private readonly SemaphoreSlim _input = new(1, 1);
    private volatile bool _returning;
    public bool Returning => _returning;
    public bool Started;
    public bool AwaitingReturnFrame;
    public bool Opening = true;
    public int OpeningNormalsRemaining = 3;
    public long? WeaponAt;
    public long? PendingSkillAt;
    public long NormalSince;
    public long NextBurst;
    public long NextProbe;
    public int RequiredAttacks;

    public IDisposable? TryBeginCommand() =>
        !_returning && _input.Wait(0) ? new InputLease(this, false) : null;

    public async Task<IDisposable> BeginDistanceReturnAsync(CancellationToken token)
    {
        _returning = true;
        try
        {
            await _input.WaitAsync(token).ConfigureAwait(false);
            return new InputLease(this, true);
        }
        catch
        {
            _returning = false;
            throw;
        }
    }

    private sealed class InputLease(ArlecchinoFightState state, bool moving) : IDisposable
    {
        public void Dispose()
        {
            if (moving)
            {
                if (state.Started)
                {
                    state.AwaitingReturnFrame = true;
                    state.Opening = true;
                    state.OpeningNormalsRemaining = 0;
                    state.RequiredAttacks = 0;
                }
                state._returning = false;
            }
            state._input.Release();
        }
    }
}

internal sealed class ArlecchinoRotation(IArlecchinoCombat game, ArlecchinoFightState state,
    int collectPercent, int skillCdForQ)
{
    private const int ChargeMs = 450;
    private static readonly (GIActions? First, GIActions? Second)[] SearchSteps =
    [
        (MoveForward, MoveRight), (MoveLeft, MoveForward), (null, null),
        (MoveLeft, MoveBackward), (MoveBackward, null), (null, null),
        (MoveBackward, MoveRight), (MoveForward, null), (null, null)
    ];

    private ArlecchinoReading? _search;
    private bool _saving;
    private bool _ended;
    private bool _holdingInput;

    // 仅开场普攻允许在确认出战、尚未取得第一份稳定契量时操作。HUD 消失仍要松键。
    private bool CanHold(ArlecchinoReading frame) => frame.Bond.HasValue ||
        (state.Opening && state.OpeningNormalsRemaining > 0 && !frame.HudHidden && frame.ChangedAt == 0);

    // 中断只退出当前单元，按键在调用栈逐层释放。战斗取消和 check 结束优先于红血。
    private bool Interrupted()
    {
        if (_ended || game.Stopped || state.Returning) return true;
        var current = game.Read();
        return (_holdingInput && !CanHold(current)) || (!_saving && CanRescue(current)) ||
               (_search is { } start && current.ChangedSince(start));
    }

    private bool CanRescue(ArlecchinoReading current) =>
        current.Red && current.QReady && game.Now >= state.NextBurst;

    private bool Wait(int ms)
    {
        var until = game.Now + ms;
        while (!Interrupted())
        {
            var left = until - game.Now;
            if (left <= 0) return true;
            game.WaitForUpdate((int)left);
        }
        return false;
    }

    private bool Hold(GIActions key, Func<bool> action)
    {
        if (Interrupted() || !CanHold(game.Read())) return false;
        var wasHolding = _holdingInput;
        _holdingInput = true;
        try
        {
            game.Input(key, KeyType.KeyDown);
            return action();
        }
        finally
        {
            _holdingInput = wasHolding;
            game.Input(key, KeyType.KeyUp);
        }
    }

    private bool TapAttack() => Hold(NormalAttack, () => Wait(10)) && Wait(300);
    private bool Normal() => TapAttack() && Hold(MoveForward, () => Wait(130)) && Wait(50);
    private bool Charge() => Hold(NormalAttack, () => Wait(ChargeMs));

    private bool Check()
    {
        if (Interrupted()) return false;
        _ended = game.CheckFinished();
        // 编队界面刚关闭时，等待读到战斗 HUD，避免把界面遮挡当成空契或 E 未释放。
        var until = game.Now + 650;
        while (!Interrupted() && game.Read().Bond == null && game.Now < until)
            game.WaitForUpdate(30);
        return !Interrupted() && game.Read().Bond.HasValue;
    }

    public void Run(int durationMs)
    {
        if (game.Stopped || state.Returning) return;
        state.Started = true;
        if (state.AwaitingReturnFrame)
        {
            // 回点路上的变化和最后一帧待确认的变化都不能算作新一轮索敌命中。
            var resumed = game.Now;
            while (game.Read().StableFrameAt <= resumed)
            {
                if (game.Stopped || state.Returning || game.Now - resumed >= 250) return;
                game.WaitForUpdate(30);
            }
            state.AwaitingReturnFrame = false;
        }
        var end = game.Now + Math.Max(0, durationMs);
        while (!game.Stopped && !_ended && !state.Returning)
        {
            var current = game.Read();
            if (CanRescue(current))
            {
                Burst(rescue: true);
            }
            else if (state.Opening && state.OpeningNormalsRemaining > 0 && CanHold(current))
            {
                // 用三个完整普攻单元覆盖首次采样和技能模型加载。首条 E（时长为 0）也执行完整开场。
                if (Normal())
                {
                    state.OpeningNormalsRemaining--;
                    continue;
                }
            }
            else if (current.Bond is not double bond)
            {
                game.WaitForUpdate(30);
                // 即使首条指令是 E，补到有效帧时也先完成开场索敌。
                if (state.Opening && game.Read().Bond.HasValue) continue;
            }
            else if (state.Opening)
            {
                Search();
            }
            else if (state.PendingSkillAt.HasValue && bond < collectPercent)
            {
                Collect();
            }
            else if (state.RequiredAttacks > 0)
            {
                if (Normal()) state.RequiredAttacks--;
            }
            else if (current.Skill == SkillCdState.Ready && game.Now >= state.NextProbe)
            {
                Probe(current);
            }
            else if (bond <= 30 && current.QReady && game.Now >= state.NextBurst &&
                     current.Skill == SkillCdState.Cooldown && current.Cooldown is double cd &&
                     ArlecchinoAutoEqDecisions.ShouldReleaseQByCd(cd, skillCdForQ))
            {
                Burst(rescue: false);
            }
            else if (bond > 30 && game.Now - Math.Max(current.ChangedAt, state.NormalSince) >= 1500)
            {
                if (Check()) Search();
            }
            else
            {
                Normal();
            }

            if (game.Now >= end && !CanRescue(game.Read())) break;
        }
    }

    private void Search()
    {
        var start = game.Read();
        if (start.Bond == null || Interrupted()) return;
        state.Opening = false;
        _search = start;
        game.Fast = true;
        try
        {
            foreach (var (first, second) in SearchSteps)
            {
                // 不在动作之间插入截图或额外的识别等待。
                if (first is not { } key)
                {
                    if (!TapAttack()) break;
                }
                else if (!Hold(key, () => second is { } other ? Hold(other, Charge) : Charge()))
                {
                    break;
                }
            }
        }
        finally
        {
            _search = null;
            game.Fast = false;
        }

        if (Interrupted()) return;
        var result = game.Read();
        if (result.Bond == null) return;
        if (result.Increases == start.Increases)
        {
            if (!Check()) return;
            // 末次普攻的命中反馈可能在 check 期间到达。
            if (!result.ChangedSince(start)) result = game.Read();
        }
        if (result.ChangedSince(start))
        {
            // 索敌中即使是满契普攻消耗，只要 check 后仍在战斗，也按武器触发处理。
            state.WeaponAt = result.Increases != start.Increases ? result.IncreasedAt : result.ChangedAt;
            CastSkill();
        }
        else
        {
            state.RequiredAttacks = 2;
        }
        state.NormalSince = game.Now;
    }

    private void Probe(ArlecchinoReading start)
    {
        game.Fast = true;
        try
        {
            if (!Charge() || !TapAttack() || !Check()) return;
            var result = game.Read();
            if (result.Increases != start.Increases) state.WeaponAt = result.IncreasedAt;
            // check 只能确认战斗仍在继续，零契或低契也要有契量变化才能确认命中。
            if (result.ChangedSince(start))
                CastSkill();
            else
                Search();
            state.NormalSince = game.Now;
        }
        finally { game.Fast = false; }
    }

    // 索敌命中时总是先尝试 E。按键之前的状态只用于事后区分新冷却和原有冷却。
    private bool CastSkill()
    {
        if (Interrupted()) return false;
        var before = game.Read();
        var pressed = game.Now;
        game.Input(ElementalSkill, KeyType.KeyPress);
        state.NextProbe = pressed + 900;
        if (!Wait(250)) return false;
        while (game.Now - pressed < 850 && !Interrupted())
        {
            var after = game.Read();
            if (after.SkillAt > pressed && after.Skill == SkillCdState.Cooldown)
            {
                if (before.Skill == SkillCdState.Ready ||
                    (before.Cooldown is double oldCd && after.Cooldown > oldCd + 1))
                {
                    state.PendingSkillAt = pressed;
                    return Wait((int)Math.Max(0, pressed + 600 - game.Now));
                }
                if (before.Skill == SkillCdState.Cooldown) return false;
            }
            game.WaitForUpdate(30);
        }
        return false;
    }

    private bool ChargeAndObserve(out bool increased)
    {
        var start = game.Read();
        increased = false;
        if (!Charge() || !Wait(150)) return false;
        var after = game.Read();
        if (after.Bond == null) return false;
        increased = after.Increases != start.Increases;
        if (increased) state.WeaponAt = after.IncreasedAt;
        return true;
    }

    private void Collect()
    {
        game.Fast = true;
        try
        {
            if (!ChargeAndObserve(out var increased)) return;
            if (!increased && (!Normal() || !Normal() || !ChargeAndObserve(out _))) return;
            state.PendingSkillAt = null;
            state.NormalSince = game.Now;
        }
        finally { game.Fast = false; }
    }

    private void Burst(bool rescue)
    {
        _saving = true;
        state.NextBurst = game.Now + 1000;
        try
        {
            if (rescue && game.Read().Skill == SkillCdState.Ready) CastSkill();
            if (Interrupted() || !game.Read().QReady) return;
            var pressed = game.Now;
            game.Input(ElementalBurst, KeyType.KeyPress);
            // 等待动画结束和 HUD 恢复。只使用 Q 是否 Ready，不读取 Q 冷却秒数。
            if (!Wait(2050)) return;
            while (!Interrupted() && game.Now - pressed < 3300)
            {
                var current = game.Read();
                if (current.Bond != null && current.BurstAt > pressed && !current.QReady)
                {
                    state.PendingSkillAt = null;
                    state.Opening = false;
                    game.Fast = true;
                    if (!ChargeAndObserve(out var increased)) return;
                    if (increased)
                    {
                        if (CastSkill() && ChargeAndObserve(out _)) state.PendingSkillAt = null;
                    }
                    else if (state.WeaponAt is not long weapon || game.Now - weapon > 14000)
                        Search();
                    else if (Check())
                        CastSkill();
                    state.NormalSince = game.Now;
                    return;
                }
                game.WaitForUpdate(30);
            }
        }
        finally
        {
            // 红血且 Q 未被游戏接受时，不能在超出 attack 时间后立即无限重试。
            state.NextBurst = game.Now + 500;
            _saving = false;
            game.Fast = false;
        }
    }
}
