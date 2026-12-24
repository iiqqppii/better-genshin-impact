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
    private long? _unknownSkillSince;
    private bool _quietDue;
    private int _rounds, _hits;
    private double _beforeAttack;
    private long _since;
    private long _lastSkill = -900;
    private long _lastBurst = -1500;
    private long? _hiddenSince;
    private long? _confirmSkill;
    private bool _wasReady;
    private double? _previousCd;
    private bool _openingSkill;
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
        Current = Phase.Main;
        return Checkpoint.Returned;
    }

    private void Begin(Phase phase, ServantFrame frame, Step[] steps)
    {
        Current = phase;
        _actionStart = frame;
        _sequence.Start(steps);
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

    private void PressSkill(long now, ServantFrame f, bool opening)
    {
        _lastSkill = now;
        _confirmSkill = now;
        _wasReady = f.Skill == SkillCdState.Ready;
        _previousCd = f.Seconds;
        _openingSkill = opening;
        send(Button.Skill, Stroke.Press);
    }

    private void ConfirmSkill(ServantFrame f)
    {
        if (_confirmSkill is not { } pressed) return;
        if (f.Time - pressed > 900) { _confirmSkill = null; return; }
        if (f.Time - pressed < 60 || f.Skill != SkillCdState.Cooldown ||
            (!_wasReady && !(f.Seconds > _previousCd + 1))) return;

        _confirmSkill = null;
        SkillConfirmedAt = f.Time;
        Pending = true;
        if (_openingSkill && options.CollectOpening && Current == Phase.Normal)
        {
            Begin(Phase.Collect, f, ServantScript.Collect);
        }
        else if (Current == Phase.Normal && f.Bond < options.CollectBelow)
        {
            _sequence.Stop();
            Current = Phase.Main;
        }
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
        if (Current is not (Phase.OpeningSkill or Phase.Skill)) _unknownSkillSince = null;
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
            if (f.Time - _lastBurst >= 100 && (f.Burst == BurstReadyState.Cooldown || f.Time - _hiddenSince >= 150))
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
                PressSkill(now, f, false);
                _since = now;
                Current = Phase.Emergency;
            }
            return Checkpoint.None;
        }
        // 采样线程已确认主界面和出战角色。开场普攻本身不依赖契量，
        // 留有上一场的契、暂时读不准时也可以开打，变化仍须由有效读数确认。
        if (!_started)
        {
            _started = true;
            Begin(Phase.Opening, f, options.Opening);
        }

        if (f.Bond == null && Current != Phase.Opening)
        {
            _unreadableSince ??= now;
            if (now - _unreadableSince < 1500)
            {
                Pause(now);
                return Checkpoint.None;
            }
            // 持续读不到契时只能普攻，不能推断空契、收契或进入 E 试探。
            // 其他分支保留进度，先交给 TXT 检查，恢复读数后再续接。
            if (Current is Phase.Main or Phase.OpeningSkill or Phase.Skill)
                Begin(Phase.Normal, f, options.Normal);
            if (Current != Phase.Normal)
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
                    Begin(Phase.Probe, f, ServantScript.Probe);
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
                {
                    _weaponAt = now;
                    Current = Phase.Skill;
                }
                else if (f.Bond > 30) Begin(Phase.High, f, options.Normal);
                else
                {
                    _rounds = _hits = 0;
                    _since = now;
                    Current = Phase.Search;
                }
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
            case Phase.OpeningSkill:
            case Phase.Skill:
                if (now - _lastSkill < 900) break;
                // check 后留出重新识别 E 的时间。持续未知则跳过这次 E，继续普攻。
                if (f.Skill == SkillCdState.Unknown && now - (_unknownSkillSince ??= now) < 250) break;
                if (f.Skill == SkillCdState.Ready)
                    PressSkill(now, f, Current == Phase.OpeningSkill);
                // E 确认与普攻并行，确认后可立即让位给开局重击。
                Begin(Phase.Normal, f, options.Normal);
                break;
            case Phase.Collect:
            case Phase.RetryCollect:
                if (!_sequence.Complete(now)) break;
                if (f.Increases > _actionStart.Increases) _weaponAt = now;
                else if (Current == Phase.Collect)
                {
                    Begin(Phase.RetryNormal, f, options.Normal);
                    break;
                }
                Pending = false;
                Current = Phase.Main;
                break;
            case Phase.RetryNormal:
                if (_sequence.Complete(now)) Begin(Phase.RetryCollect, f, ServantScript.Collect);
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
