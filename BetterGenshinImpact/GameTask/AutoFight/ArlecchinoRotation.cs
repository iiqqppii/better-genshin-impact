using System;
using System.Collections.Generic;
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

    // 采样间隔过长时监控会重建基线，不会递增计数。仅在同一轮零契索敌内补认稳定的新契条。
    public bool SearchIncreasedSince(ArlecchinoReading start) =>
        Increases != start.Increases || (start.Bond == 0 && Bond > 0 && StableFrameAt > start.StableFrameAt);

    public bool SearchHitSince(ArlecchinoReading start) =>
        Decreases != start.Decreases || SearchIncreasedSince(start);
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
    public bool NeedsAttackBeforeCheck;
    public long NextCheckAt;

    // 等待可读画面后直接索敌，跨 TXT 指令保留，不重做开场三次普攻。
    public void QueueSearch()
    {
        Opening = true;
        OpeningNormalsRemaining = 0;
    }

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
                    state.QueueSearch();
                    state.NeedsAttackBeforeCheck = false;
                }
                state._returning = false;
            }
            state._input.Release();
        }
    }
}

internal sealed class ArlecchinoRotation(IArlecchinoCombat game, ArlecchinoFightState state,
    int collectPercent, int skillCdForQ, ArlecchinoActionScript? searchScript = null,
    ArlecchinoActionScript? normalScript = null)
{
    private readonly List<GIActions> _held = new(5);
    private long? _lastMouseUp;
    private long? _tapStarted;
    private ArlecchinoReading? _search;
    private enum CheckPoint { SearchMiss, SearchDecrease, ProbeMiss, Stalled, AfterBurst }
    private enum NextAction { None, Normal, Skill }
    private readonly record struct CheckRequest(CheckPoint Point, ArlecchinoReading Start);
    private CheckRequest? _request;
    private bool _checkFollows;
    private bool _partyKeyPressed;
    private NextAction _nextAction;
    private bool _saving;
    private bool _ended;
    private bool _acted;
    private bool _checkedDuringAction;
    private const int CheckIntervalMs = 1500;
    private CheckScope? _check;
    internal string? CheckReason => _request?.Point switch
    {
        CheckPoint.SearchMiss => "整轮索敌未命中",
        CheckPoint.SearchDecrease => "索敌减契",
        CheckPoint.ProbeMiss => "E 就绪，重击和两次普攻后契量未变",
        CheckPoint.Stalled => "契量超过 30% 且 1.5 秒未变",
        CheckPoint.AfterBurst => "Q 后重击未增契",
        _ => null
    };
    internal bool AwaitingTxtCheck => _checkFollows && _request.HasValue;
    internal bool ActionCompleted { get; private set; }
    internal bool NeedsEndCheck => ActionCompleted && !_checkedDuringAction;

    // 必须在执行 TXT 指令前重置。切人或出战确认失败时，可能根本没有进入 Run。
    internal void BeginTxtAction(bool checkFollows = false)
    {
        _checkFollows = checkFollows;
        if (state.AwaitingReturnFrame)
        {
            // 回点已安排重新索敌，不能再使用上个位置的命中或技能决定。
            _request = null;
            _nextAction = NextAction.None;
        }
        _acted = false;
        _checkedDuringAction = false;
        ActionCompleted = false;
    }

    // 仅开场普攻允许在确认出战、尚未取得第一份稳定契量时操作。HUD 消失仍要松键。
    private bool CanHold(ArlecchinoReading frame) => frame.Bond.HasValue ||
        (state.Opening && state.OpeningNormalsRemaining > 0 && !frame.HudHidden && frame.ChangedAt == 0);

    // 中断只退出当前单元，按键由执行器统一释放。战斗取消和 check 结束优先于红血。
    private bool Interrupted()
    {
        if (_ended || game.Stopped || state.Returning) return true;
        var current = game.Read();
        return (_held.Count != 0 && !CanHold(current)) || (!_saving && CanRescue(current)) ||
               (_search is { } start && current.SearchHitSince(start)) ||
               (!_partyKeyPressed && _request is { Point: CheckPoint.ProbeMiss, Start: var probe } && current.ChangedSince(probe)) ||
               (_request is { Point: CheckPoint.Stalled, Start: var stalled } && (current.Bond is not > 30 || current.ChangedSince(stalled) ||
                                            current.ChangedAt != stalled.ChangedAt));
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

    private bool Press(GIActions key, bool charge = false)
    {
        if (Interrupted() || !CanHold(game.Read())) return false;
        _held.Add(key);
        game.Input(key, KeyType.KeyDown);
        if (key == NormalAttack)
        {
            _acted = true;
            if (charge) state.NeedsAttackBeforeCheck = true;
            // 刚松开重击就按下的点击，游戏有可能把它和上一次按键合并。
            _tapStarted = !charge && (_lastMouseUp == null || game.Now - _lastMouseUp >= 100) ? game.Now : null;
        }
        return true;
    }

    private void Release(GIActions key, bool completed)
    {
        game.Input(key, KeyType.KeyUp);
        _held.Remove(key);
        if (key != NormalAttack) return;
        _lastMouseUp = game.Now;
        // 中途松键或仅按了 10ms 不能证明普攻已经打出，保留重击或技能后的补攻标记。
        if (completed && _tapStarted is long start && game.Now - start >= 60)
            state.NeedsAttackBeforeCheck = false;
    }

    // 直接点按，调用 Avatar.Attack 会重新进入特化主循环。中断时也要松开鼠标。
    private bool Tap()
    {
        var completed = false;
        try
        {
            if (!Press(NormalAttack)) return false;
            completed = Wait(100);
            return completed;
        }
        finally
        {
            if (_held.Contains(NormalAttack)) Release(NormalAttack, completed);
        }
    }

    private bool Execute(ArlecchinoActionScript script)
    {
        try
        {
            foreach (var step in script.Steps)
            {
                if (step.TapCount > 0)
                {
                    for (var i = 0; i < step.TapCount; i++)
                        if (!Tap() || !Wait(100)) return false;
                }
                else if (step.WaitMs > 0)
                {
                    if (!Wait(step.WaitMs)) return false;
                }
                else if (step.Type == KeyType.KeyDown)
                {
                    if (!Press(step.Key, step.IsCharge)) return false;
                }
                else
                {
                    Release(step.Key, completed: true);
                }
            }
            return true;
        }
        finally
        {
            // 用户可以交叉松键。中断时仅逆序释放本单元仍按住的键，之后才允许 check、回点或施放技能。
            while (_held.Count > 0) Release(_held[^1], completed: false);
        }
    }

    private bool Normal() => Execute(normalScript ?? ArlecchinoActionScript.Normal);
    private bool Charge() => Execute(ArlecchinoActionScript.Charge);
    private bool TapBeforeCheck() => Wait(150) && Tap();

    // 一次检查包含补普攻、按 L、识别和 BGI 可选的派蒙二次确认。
    // 仅在实际按过 L 后合并短时间内的重复请求，不延长按键前后配置的等待。
    internal sealed class CheckScope(ArlecchinoRotation owner) : IDisposable
    {
        internal bool Opened;

        public void Dispose() => owner.EndCheck(this);
    }

    private void EndCheck(CheckScope check)
    {
        if (check.Opened) state.NextCheckAt = game.Now + CheckIntervalMs;
        Interlocked.Exchange(ref _check, null);
    }

    internal CheckScope? TryBeginCheck()
    {
        var check = new CheckScope(this);
        if (Interlocked.CompareExchange(ref _check, check, null) != null) return null;
        if (game.Now >= state.NextCheckAt) return check;
        check.Dispose();
        return null;
    }

    // 特化内部、TXT 显式 check 和外层指令结束检查共用。仅在实际检查启用时调用。
    internal bool PrepareCheck(int preCheckDelayMs)
    {
        if (state.NeedsAttackBeforeCheck && !TapBeforeCheck()) return false;
        return Wait(preCheckDelayMs);
    }

    // 若最新画面刚出现小幅变化，先等监控确认，不能趁候选帧未确认时打开编队。
    private bool CanContinueCheck => !Interrupted() && (_request?.Point != CheckPoint.Stalled || game.Read().StableFrameAt > 0);

    internal bool TryStartCheck()
    {
        if (_check is not { Opened: false } check || !CanContinueCheck) return false;
        check.Opened = true;
        _checkedDuringAction = true;
        // 按 L 前的迟到命中可以取消检查。按 L 后以战斗结束判断为准，不跨编队画面判命中。
        _partyKeyPressed = true;
        return true;
    }

    private void RequestCheck(CheckPoint point, ArlecchinoReading start = default)
    {
        if (Interrupted()) return;
        _request = new CheckRequest(point, start);
        _partyKeyPressed = false;
        // attack 后紧跟同角色 check 时，只交出执行权。等待和按 L 均由 TXT 的 check 负责。
        if (_checkFollows) return;

        // 旧脚本没有后继 check，仍在本段内检查并执行相同的后续动作。
        CompleteTxtCheck(game.CheckFinished());
        if (!Interrupted() && game.Read().Bond.HasValue)
        {
            if (state.Opening) Search();
            else ResumeAction();
        }
    }

    // 只记录下一步，不在 TXT 的 check 中出招。保留重击前的基线，直到按 L 或取消检查。
    internal void CompleteTxtCheck(bool finished)
    {
        _ended |= finished;
        var pending = _request;
        _request = null;
        if (pending is not { } request || Interrupted() || state.AwaitingReturnFrame) return;
        var current = game.Read();
        var start = request.Start;
        switch (request.Point)
        {
            case CheckPoint.SearchMiss:
            case CheckPoint.SearchDecrease:
                // 包括补攻和等待期间才确认的命中。
                if (current.SearchHitSince(start))
                {
                    RecordSearchHit(start, current);
                    _nextAction = NextAction.Skill;
                }
                else _nextAction = NextAction.Normal;
                break;
            case CheckPoint.ProbeMiss:
                if (!_partyKeyPressed && current.ChangedSince(start))
                {
                    if (current.Increases != start.Increases) state.WeaponAt = current.IncreasedAt;
                    _nextAction = NextAction.Skill;
                }
                else state.QueueSearch();
                break;
            case CheckPoint.Stalled:
                if (current.ChangedSince(start) || current.Bond <= 30) break;
                if (!_partyKeyPressed && (current.StableFrameAt == 0 || current.ChangedAt != start.ChangedAt)) break;
                state.QueueSearch();
                break;
            case CheckPoint.AfterBurst:
                _nextAction = NextAction.Skill;
                break;
        }
    }

    private void ResumeAction()
    {
        var action = _nextAction;
        _nextAction = NextAction.None;
        if (action == NextAction.Normal)
        {
            state.NormalSince = game.Now;
            Normal();
        }
        else if (action == NextAction.Skill)
        {
            CastSkill();
            state.NormalSince = game.Now;
        }
    }

    public void Run(int durationMs)
    {
        if (game.Stopped || _ended || state.Returning || AwaitingTxtCheck) return;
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
                _nextAction = NextAction.None;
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
            else if (_nextAction != NextAction.None)
            {
                ResumeAction();
            }
            else if (state.PendingSkillAt.HasValue && bond < collectPercent)
            {
                Collect();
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
            else if (bond > 30 && current.StableFrameAt > 0 &&
                     game.Now - Math.Max(current.ChangedAt, state.NormalSince) >= 1500)
            {
                RequestCheck(CheckPoint.Stalled, current);
            }
            else
            {
                Normal();
            }

            if (AwaitingTxtCheck) return;
            if (game.Now >= end && !CanRescue(game.Read()))
            {
                ActionCompleted = _acted && !game.Stopped && !_ended && !state.Returning && !game.Read().HudHidden;
                break;
            }
        }
    }

    private void Search()
    {
        var start = game.Read();
        if (start.Bond == null || Interrupted()) return;
        state.Opening = false;
        _search = start;
        game.Fast = true;
        bool completed;
        try
        {
            completed = Execute(searchScript ?? ArlecchinoActionScript.Search);
        }
        finally
        {
            _search = null;
            game.Fast = false;
        }

        if (Interrupted()) return;
        var result = game.Read();
        // 短暂遮挡仍须立刻松键，但不要丢掉零契重击后刚出现的增契。
        if (start.Bond == 0 && result.Bond == null)
        {
            var until = game.Now + 250;
            while (result.Bond == null && game.Now < until)
            {
                if (!Wait(10)) return;
                result = game.Read();
            }
        }
        if (result.Bond == null) return;
        if (!result.SearchIncreasedSince(start))
        {
            if (!completed && !result.ChangedSince(start)) return;
            RequestCheck(result.ChangedSince(start) ? CheckPoint.SearchDecrease : CheckPoint.SearchMiss, start);
            return;
        }
        RecordSearchHit(start, result);
        CastSkill();
        state.NormalSince = game.Now;
    }

    private void RecordSearchHit(ArlecchinoReading start, ArlecchinoReading result)
    {
        // 满契普攻消耗并确认继续战斗时，也按武器触发处理。
        state.WeaponAt = result.Increases != start.Increases ? result.IncreasedAt : result.ChangedAt;
    }

    private void Probe(ArlecchinoReading start)
    {
        game.Fast = true;
        try
        {
            if (!Charge()) return;
            // 重击已确认增契时直接放 E，否则在第一轮普攻前留出 100ms，也接收迟到的增契。
            if (game.Read().Increases == start.Increases && !Wait(100)) return;
            var result = game.Read();
            if (result.Increases == start.Increases)
            {
                if (!Normal() || !Normal()) return;
                // 两个单元已完整执行。默认普攻只按 10ms，不能再为此前的重击补第三次普攻。
                if (_tapStarted.HasValue) state.NeedsAttackBeforeCheck = false;
                result = game.Read();
            }

            if (!result.ChangedSince(start))
            {
                RequestCheck(CheckPoint.ProbeMiss, start);
                return;
            }

            if (result.Increases != start.Increases) state.WeaponAt = result.IncreasedAt;
            CastSkill();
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
        _acted = true;
        state.NeedsAttackBeforeCheck = true;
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
            _acted = true;
            state.NeedsAttackBeforeCheck = true;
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
                    else
                        RequestCheck(CheckPoint.AfterBurst);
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
