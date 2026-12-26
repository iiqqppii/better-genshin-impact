using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal enum Phase
{
    Opening, OpeningSkill, Main, Normal, Probe, High, Search, Move, Aim, Strike, Evaluate,
    Skill, Collect, RetryNormal, RetryCollect, Emergency, ConfirmBurst, Recover
}

internal enum Checkpoint { None, OpeningComplete, OpeningHit, TargetFound, Miss, Quiet, Returned, BondUnavailable }

/// <summary>战斗线程独占。一场一个实例，仅通过 TXT check 交接并保存续接阶段。</summary>
internal sealed class ServantCombat(ServantOptions options, Action<Button, Stroke> send)
{
    private readonly ServantSequence _sequence = new(send);
    private ServantFrame _actionStart = null!; // 进入各脚本时的不可变快照
    private long? _normalSince;
    private long? _unreadableSince;
    private bool _quietDue;
    private int _rounds, _hits;
    private double _beforeAttack;
    private long _since;
    private long _lastSkill = -900;
    private double? _bondAtCheck;
    private long _lastBurst = -1500;
    private long? _hiddenSince;
    private long? _confirmSkill;
    private bool _wasReady;
    private double? _previousCd;
    private bool _needNormal;
    private bool _started;
    private long? _weaponAt;

    public Phase Current { get; private set; } = Phase.Opening;
    public bool Pending { get; private set; }
    public long? SkillConfirmedAt { get; private set; }
    public bool WeaponAvailable(long now) => _weaponAt == null || now - _weaponAt >= 14000;
    public bool NeedsFacing => Current is Phase.Search or Phase.Aim or Phase.Evaluate;
    public bool FastSampling => Current is Phase.Probe or Phase.Collect or Phase.RetryCollect || _confirmSkill.HasValue;
    public bool NeedsCooldown => Current is Phase.Main or Phase.Normal or Phase.Emergency || _confirmSkill.HasValue;

    public void Pause(long now)
    {
        _normalSince = null;
        _sequence.Pause(now);
    }

    private void EndNormalRun()
    {
        _normalSince = null;
        _quietDue = false;
    }

    public Checkpoint Returned()
    {
        EndNormalRun();
        _unreadableSince = null;
        _sequence.Stop();
        _started = true;
        _confirmSkill = null;
        _bondAtCheck = null;
        Current = Phase.Main;
        return Checkpoint.Returned;
    }

    private void Begin(Phase phase, ServantFrame frame, Step[] steps)
    {
        Current = phase;
        _actionStart = frame;
        _sequence.Start(steps);
    }

    private void AfterProbeMiss(long now, ServantFrame frame)
    {
        if (frame.Bond > 30)
            Begin(Phase.High, frame, options.Normal);
        else
        {
            _rounds = _hits = 0;
            _since = now;
            Current = Phase.Search;
        }
    }

    private Checkpoint Handoff(Checkpoint reason, Phase next)
    {
        _sequence.Stop();
        Current = next;
        if (reason == Checkpoint.Miss) _needNormal = true;
        return reason;
    }

    // 独立于原版 ArlecchinoAutoEqDecisions 的严格大于门控。只在 Main 边界使用。
    internal bool LowBondBurst(ServantFrame f) =>
        f.Bond is <= 30 && f.Skill == SkillCdState.Cooldown &&
        f.Seconds > options.CooldownForBurst && f.Burst == BurstReadyState.Ready;

    private void PressSkill(long now, ServantFrame? emergency = null)
    {
        _lastSkill = now;
        _confirmSkill = now;
        // 常规 E 已在进入流程前确认就绪。只有红血抢救可能在冷却中尝试 E。
        _wasReady = emergency == null || emergency.Skill == SkillCdState.Ready;
        _previousCd = emergency?.Seconds;
        send(Button.Skill, Stroke.Press);
    }

    private void ConfirmSkill(ServantFrame f)
    {
        if (_confirmSkill is not { } pressed) return;
        if (f.Time - pressed > 900) { _confirmSkill = null; return; }
        // 契量帧比技能分类更新得快，不能用按键前缓存的冷却结果确认本次施放。
        long sampledAt = f.SkillsAt ?? f.Time;
        if (sampledAt - pressed < 60 || f.Skill != SkillCdState.Cooldown ||
            (!_wasReady && !(f.Seconds > _previousCd + 1))) return;

        _confirmSkill = null;
        SkillConfirmedAt = sampledAt;
        Pending = true;
    }

    private void Burst(long now)
    {
        _sequence.Stop();
        send(Button.Burst, Stroke.Press);
        _lastBurst = now;
        _hiddenSince = null;
        Current = Phase.ConfirmBurst;
    }

    public Checkpoint Tick(long now, ServantFrame? frame)
    {
        var result = Advance(now, frame);
        if (result is Checkpoint.OpeningHit or Checkpoint.TargetFound)
            _bondAtCheck = frame?.Bond;
        if (result != Checkpoint.None || Current is not (Phase.Main or Phase.Normal))
            EndNormalRun();
        return result;
    }

    private Checkpoint Advance(long now, ServantFrame? f)
    {
        if (f == null || !f.Fresh(now) || f.HudHidden && Current != Phase.ConfirmBurst)
        {
            _unreadableSince = null;
            Pause(now);
            return Checkpoint.None;
        }

        if (Current == Phase.ConfirmBurst)
        {
            // 单帧派蒙漏检不能算 Q 成功。持续进入动画或明确转为冷却才清掉旧契。
            _hiddenSince = f.HudHidden ? _hiddenSince ?? f.Time : null;
            bool cooldown = f.Burst == BurstReadyState.Cooldown && (f.SkillsAt ?? f.Time) - _lastBurst >= 100;
            if (cooldown || f.Time - _hiddenSince >= 150)
            {
                Pending = false;
                _confirmSkill = null;
                Current = Phase.Recover;
            }
            else if (now - _lastBurst >= 800) Current = Phase.Main;
            return Checkpoint.None;
        }
        if (Current == Phase.Recover)
        {
            if (now - _lastBurst < 2000) return Checkpoint.None;
            Current = Phase.Main;
        }

        // 只记录实际按下重击后的增契。用增契帧计时，冷却期内收契不会重置计时。
        if (Current is Phase.Probe or Phase.Collect or Phase.RetryCollect &&
            f.WeaponGainAt is { } gain && gain > _sequence.AttackStartedAt && WeaponAvailable(gain))
            _weaponAt = gain;

        ConfirmSkill(f);
        if (Current == Phase.Emergency)
        {
            if (now - _since >= 100) Burst(now);
            return Checkpoint.None;
        }

        bool canBurst = f.Burst == BurstReadyState.Ready && now - _lastBurst >= 1500;
        if (f.Red && canBurst)
        {
            _started = true;
            _sequence.Stop();
            // 最近 900ms 已按过 E 时直接接 Q，绝不为了等 E 延误保命。
            if (now - _lastSkill < 900) Burst(now);
            else
            {
                PressSkill(now, emergency: f);
                _since = now;
                Current = Phase.Emergency;
            }
            return Checkpoint.None;
        }
        // 采样线程已确认主界面并按配置检查出战角色。开场普攻本身不依赖契量，
        // 留有上一场的契、暂时读不准时也可以开打，变化仍须由有效读数确认。
        if (!_started)
        {
            _started = true;
            Begin(Phase.Opening, f, options.Opening);
        }

        // check 只判断战斗是否结束。续接已决定的 E 时无需再读 E 或等契量恢复。
        if (Current is Phase.OpeningSkill or Phase.Skill)
        {
            // check 的界面切换可能让第一帧契量暂时未知，沿用交接时的有效读数。
            var bond = f.Bond ?? _bondAtCheck;
            _bondAtCheck = null;
            PressSkill(now);
            if ((Current == Phase.OpeningSkill && options.CollectOpening) || bond < options.CollectBelow)
                Begin(Phase.Collect, f, ServantScript.Collect);
            else
                Begin(Phase.Normal, f, options.Normal);
            return Checkpoint.None;
        }

        // 低契读数晚于 E 到达时，也不等普攻单元结束或 E 冷却确认。
        if (Current == Phase.Normal && (_confirmSkill.HasValue || Pending) && f.Bond < options.CollectBelow)
        {
            if (Pending && canBurst && LowBondBurst(f))
            {
                Burst(now);
                return Checkpoint.None;
            }
            Begin(Phase.Collect, f, ServantScript.Collect);
        }

        if (Current == Phase.Collect && _sequence.AttackStartedAt == null)
        {
            // 从 E 按键计时，期间仍可响应红血、回点和取消。重击前重新取基准。
            if (now - _lastSkill < options.ChargeDelayMs) return Checkpoint.None;
            _actionStart = f;
        }

        if (f.Bond == null && Current != Phase.Opening)
        {
            _unreadableSince ??= now;
            // 已在契量未知时起步的后续动作照常跑完，不把未知视为收契成功或失败。
            bool continuing = (Current is Phase.Normal or Phase.Collect) && _actionStart.Bond == null;
            if (!continuing && now - _unreadableSince < 1500)
            {
                Pause(now);
                return Checkpoint.None;
            }
            // 持续读不到契时只能普攻，不能推断空契、收契或进入 E 试探。
            // 其他分支保留进度，先交给 TXT 检查，恢复读数后再续接。
            if (Current == Phase.Main) Begin(Phase.Normal, f, options.Normal);
            if (!continuing && Current != Phase.Normal)
            {
                Pause(now);
                return Checkpoint.BondUnavailable;
            }
            if (!_sequence.Complete(now)) return Checkpoint.None;
            _needNormal = false;
            return Handoff(Checkpoint.BondUnavailable, Phase.Main);
        }
        _unreadableSince = null;

        switch (Current)
        {
            case Phase.Opening:
                if (f.Bond != null && f.Skill == SkillCdState.Ready && (f.Increases > _actionStart.Increases || f.Decreases > _actionStart.Decreases))
                    return Handoff(Checkpoint.OpeningHit, Phase.OpeningSkill);
                if (_sequence.Complete(now)) return Handoff(Checkpoint.OpeningComplete, Phase.Main);
                break;
            case Phase.Main:
                if (canBurst && LowBondBurst(f))
                    Burst(now);
                else if (Pending && f.Bond < options.CollectBelow)
                    Begin(Phase.Collect, f, ServantScript.Collect);
                else if (!_needNormal && f.Skill == SkillCdState.Ready && now - _lastSkill >= 900)
                {
                    if (WeaponAvailable(now)) Begin(Phase.Probe, f, ServantScript.Probe);
                    else AfterProbeMiss(now, f);
                }
                else
                    Begin(Phase.Normal, f, options.Normal);
                break;
            case Phase.Normal:
                // 连续的短普攻单元共用时间窗。检测只读后台结果，不为等契变化暂停动作。
                _normalSince ??= now;
                _quietDue |= f.QuietDuring(_normalSince.Value);
                if (_sequence.Complete(now))
                {
                    _needNormal = false;
                    // 续接走普攻循环入口，避免连续静止时永远没有机会检查 Q、收契和 E。
                    if (_quietDue) return Handoff(Checkpoint.Quiet, Phase.Main);
                    Current = Phase.Main;
                }
                break;
            case Phase.Probe:
                if (!_sequence.Complete(now)) break;
                if (f.Increases > _actionStart.Increases)
                    Current = Phase.Skill;
                else AfterProbeMiss(now, f);
                break;
            case Phase.High:
                if (f.Decreases > _actionStart.Decreases) return Handoff(Checkpoint.TargetFound, Phase.Skill);
                if (_sequence.Complete(now)) return Handoff(Checkpoint.Miss, Phase.Main);
                break;
            case Phase.Search:
            case Phase.Move:
            case Phase.Aim:
            case Phase.Strike:
            case Phase.Evaluate:
                return Search(now, f);
            case Phase.Collect:
            case Phase.RetryCollect:
                if (!_sequence.Complete(now)) break;
                if (f.Increases == _actionStart.Increases && Current == Phase.Collect)
                {
                    Begin(Phase.RetryNormal, f, options.Normal);
                    break;
                }
                _confirmSkill = null; // 本轮收契已结束，迟到的冷却画面不能再挂上待回收标记。
                Pending = false;
                Current = Phase.Main;
                break;
            case Phase.RetryNormal:
                if (!_sequence.Complete(now)) break;
                // 按 E 后仍就绪，普攻结束回主循环重新试探，无需为这次漏放再重击。
                if (!Pending && f.Skill == SkillCdState.Ready) Current = Phase.Main;
                else Begin(Phase.RetryCollect, f, ServantScript.Collect);
                break;
        }
        return Checkpoint.None;
    }

    private Checkpoint Search(long now, ServantFrame f)
    {
        if (Current is Phase.Move or Phase.Strike)
        {
            if (_sequence.Complete(now))
            {
                Current = Current == Phase.Move ? Phase.Aim : Phase.Evaluate;
                _since = now;
            }
            return Checkpoint.None;
        }

        // 不用移动前的朝向比较转角。必须分别取得松键后、普攻后的新帧。
        if (f.Time > _since && f.Facing is { } facing)
        {
            if (Current == Phase.Search)
            {
                Begin(Phase.Move, f, ServantSearch.ReverseMove(facing));
                return Checkpoint.None;
            }
            if (Current == Phase.Aim)
            {
                _beforeAttack = facing.Arrow;
                Begin(Phase.Strike, f, options.Search);
                return Checkpoint.None;
            }
            if (ServantSearch.Turned(_beforeAttack, facing.Arrow, options.TurnDegrees)) _hits++;
        }
        else if (now - _since < 400) return Checkpoint.None;

        if (_hits >= 2) return Handoff(Checkpoint.TargetFound, Phase.Skill);
        if (++_rounds >= 3) return Handoff(Checkpoint.Miss, Phase.Main);
        _since = now;
        Current = Phase.Search;
        return Checkpoint.None;
    }
}
