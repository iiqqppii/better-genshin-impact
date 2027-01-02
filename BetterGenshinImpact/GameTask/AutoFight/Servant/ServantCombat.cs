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
internal sealed class ServantCombat(ServantOptions options, Action<Button, Stroke> send, Action<string>? log = null,
    Func<long>? inputClock = null)
{
    private readonly ServantSequence _sequence = new(send);
    private bool _mainSecond, _highSecond, _retrySecond;
    private ServantFrame _actionStart = null!; // 进入各脚本时的不可变快照
    private long? _normalSince;
    private long? _unreadableSince;
    private bool _quietDue;
    private int _rounds, _hits;
    private double _beforeAttack;
    private long _since;
    private long _lastSkill = -900;
    private const int SkillPressIntervalMs = 100;
    private int _remainingSkillPresses;
    private long _nextSkillPressAt;
    private double? _bondAtCheck;
    private long _lastBurst = -1500;
    private long? _hiddenSince;
    private long? _confirmSkill;
    private long? _collectionStartedAt;
    private double? _bondBeforeCharge;
    private bool _collected, _waitForThreshold;
    private bool _wasReady;
    private double? _previousCd;
    private bool _started;
    private bool _awaitOpeningSkill;
    private bool _skillFromProbe;
    private long? _weaponAt;
    private (long Start, long End)? _probeWindow;

    public Phase Current { get; private set; } = Phase.Opening;
    public bool LogEnabled => options.LogEnabled?.Invoke() ?? true;
    private Action<string>? ExecutionLog => LogEnabled ? log : null;
    public bool Pending { get; private set; }
    public long? SkillConfirmedAt { get; private set; }
    public bool WeaponAvailable(long now) => _weaponAt == null || now - _weaponAt >= 15000;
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
        _mainSecond = _highSecond = _retrySecond = false;
        _unreadableSince = null;
        _sequence.Stop();
        _started = true;
        _awaitOpeningSkill = _skillFromProbe = false;
        _confirmSkill = null;
        _remainingSkillPresses = 0;
        _collectionStartedAt = null;
        _waitForThreshold = false;
        _bondAtCheck = null;
        _probeWindow = null;
        Current = Phase.Main;
        return Checkpoint.Returned;
    }

    private void Begin(Phase phase, ServantFrame frame, Step[] steps, bool skillCharge = false)
    {
        Current = phase;
        _actionStart = frame;
        _sequence.Start(steps, skillCharge);
    }

    private void AfterProbeMiss(long now, ServantFrame frame)
    {
        if (!frame.IsLowBond)
            BeginNormal(frame, Phase.High);
        else
        {
            _rounds = _hits = 0;
            _since = now;
            Current = Phase.Search;
        }
    }

    private ref bool NextIsSecond(Phase phase)
    {
        switch (phase)
        {
            case Phase.Normal: return ref _mainSecond;
            case Phase.High: return ref _highSecond;
            case Phase.RetryNormal: return ref _retrySecond;
            default: throw new ArgumentOutOfRangeException(nameof(phase));
        }
    }

    private void BeginNormal(ServantFrame frame, Phase phase = Phase.Normal) =>
        Begin(phase, frame, NextIsSecond(phase) ? options.SecondNormal : options.Normal);

    private bool CompleteNormal(long now)
    {
        // 三个入口独立轮换。真正开始执行时才占用这一套，暂停续接和预备动作不会跳号。
        if (!_sequence.Started)
        {
            ref var second = ref NextIsSecond(Current);
            second = !second;
        }
        return _sequence.Complete(now, inputClock);
    }

    // 每套脚本结束都做同样的判断。没有其他动作时，同一轮调度直接开始下一套。
    private Checkpoint RunNormal(long now, ServantFrame frame, bool canBurst)
    {
        if (!CompleteNormal(now)) return Checkpoint.None;
        if (frame.Bond == null) return Handoff(Checkpoint.BondUnavailable, Phase.Main);
        if (_quietDue) return Handoff(Checkpoint.Quiet, Phase.Main);
        if (TryMainAction(now, frame, canBurst)) return Checkpoint.None;
        BeginNormal(frame);
        CompleteNormal(now);
        return Checkpoint.None;
    }

    private bool TryMainAction(long now, ServantFrame frame, bool canBurst)
    {
        if (canBurst && LowBondBurst(frame))
        {
            Burst(now, lowBond: true);
            return true;
        }
        if (Pending && !_waitForThreshold && frame.Bond < options.CollectBelow)
        {
            Begin(Phase.Collect, frame, ServantScript.Collect);
            return true;
        }
        if (frame.Skill != SkillCdState.Ready || now - _lastSkill < 900) return false;
        if (WeaponAvailable(now))
        {
            // 就绪分类每 500ms 更新一次，覆盖分类到达前已观测到的专武增契。
            _probeWindow = (frame.Time - 500, long.MaxValue);
            Begin(Phase.Probe, frame, ServantScript.Probe);
        }
        else
        {
            _sequence.Stop();
            AfterProbeMiss(now, frame);
        }
        return true;
    }

    private Checkpoint ProbeSucceeded(long now, ServantFrame frame)
    {
        _sequence.Stop();
        _skillFromProbe = true;
        Current = Phase.Skill;
        // 试探命中不经过 TXT check，在收到结果的同一帧开始计时或发键。
        return frame.Bond < options.CollectBelow && options.ProbeSkillCharge?.Invoke() is { } combo
            ? BeginSkillCharge(now, frame, combo) : Checkpoint.None;
    }

    private Checkpoint Handoff(Checkpoint reason, Phase next)
    {
        _sequence.Stop();
        Current = next;
        return reason;
    }

    // 独立于原版 ArlecchinoAutoEqDecisions 的严格大于门控。只在 Main 边界使用。
    internal bool LowBondBurst(ServantFrame f) =>
        f.IsLowBond && f.Skill == SkillCdState.Cooldown &&
        f.Seconds > options.CooldownForBurst && f.Burst == BurstReadyState.Ready;

    private void TrackSkill(long now, ServantFrame? emergency)
    {
        _probeWindow = null;
        _lastSkill = now;
        _confirmSkill = now;
        _collectionStartedAt = null;
        _collected = _waitForThreshold = false;
        if (emergency == null) Pending = false;
        // 常规 E 已在进入流程前确认就绪。只有红血抢救可能在冷却中尝试 E。
        _wasReady = emergency == null || emergency.Skill == SkillCdState.Ready;
        _previousCd = emergency?.Seconds;
    }

    private void PressSkill(long now, ServantFrame? emergency = null)
    {
        TrackSkill(now, emergency);
        send(Button.Skill, Stroke.Press);
        _remainingSkillPresses = 2;
        _nextSkillPressAt = now + SkillPressIntervalMs;
        ExecutionLog?.Invoke(emergency != null ? "按下 E（第 1 次，红血保命）" :
            Current == Phase.OpeningSkill ? "按下 E（第 1 次，开场命中）" : "按下 E（第 1 次，E 就绪）");
    }

    private void ConfirmSkill(ServantFrame f)
    {
        if (_confirmSkill is not { } pressed) return;
        if (f.Time - pressed > 900)
        {
            _confirmSkill = null;
            ExecutionLog?.Invoke("未能确认 E 进入冷却");
            return;
        }
        // 契量帧比技能分类更新得快，不能用按键前缓存的冷却结果确认本次施放。
        long sampledAt = f.SkillsAt ?? f.Time;
        if (sampledAt - pressed < 60 || f.Skill != SkillCdState.Cooldown ||
            (!_wasReady && !(f.Seconds > _previousCd + 1))) return;

        _confirmSkill = null;
        SkillConfirmedAt = sampledAt;
        ExecutionLog?.Invoke("已确认 E 进入冷却");
        // 冷却识别可能晚于收契结果，已收契的 E 不能重新挂起。
        Pending = !_collected;
    }

    private void StartCharge(long now, ServantFrame f)
    {
        _sequence.Complete(now);
        TrackCharge(f);
    }

    private void TrackCharge(ServantFrame f)
    {
        // 每次实际按下重击时单独取基准，不计入 E 后等待或两击之间的契量变化。
        _actionStart = f;
        _collectionStartedAt = _sequence.AttackStartedAt;
        ExecutionLog?.Invoke(Current == Phase.RetryCollect ? "开始重击（补收契）" : "开始重击（收契）");
        _bondBeforeCharge = f.Bond;
        // 低契未收成时仍保留 E，避免在同一次低契期间无限重复整套重击。
        _waitForThreshold = f.Bond < options.CollectBelow;
        ObserveCollection(f);
    }

    private Checkpoint BeginSkillCharge(long now, ServantFrame f, Step[] combo)
    {
        // 前置动作期间不能让迟到的试探信号重启连招，亦不能沿用上次收契的起点。
        _skillFromProbe = false;
        _probeWindow = null;
        _collectionStartedAt = null;
        Begin(Phase.Collect, f, combo, skillCharge: true);
        return RunSkillCharge(now, f);
    }

    private Checkpoint RunSkillCharge(long now, ServantFrame f)
    {
        // 等待、移动和普攻都可在 E 之前。只在实际发出第一次 E 时登记事件。
        int previous = _sequence.SkillPresses;
        bool complete = _sequence.Complete(now);
        if (previous == 0 && _sequence.SkillPresses > 0) TrackSkill(now, null);
        for (int i = previous + 1; i <= _sequence.SkillPresses; i++)
            ExecutionLog?.Invoke($"按下 E（第 {i} 次，E 接重击脚本）");
        if ((_sequence.SkillPresses > 0 || !_sequence.IncludesSkill) &&
            _sequence.AttackStartedAt is { } attack && attack != _collectionStartedAt)
            TrackCharge(f);
        if (!complete) return Checkpoint.None;
        // 自定义动作可以只放 E、只重击或两者都省略。没有执行完整收契时不自动补招。
        if (_sequence.SkillPresses == 0 || _collectionStartedAt == null)
        {
            if (_sequence.SkillPresses > 0) _waitForThreshold = true;
            Current = Phase.Main;
            return Checkpoint.None;
        }
        if (f.Bond == null) return Handoff(Checkpoint.BondUnavailable, Phase.Main);
        FinishCharge(f);
        return Checkpoint.None;
    }

    private void FinishCharge(ServantFrame f)
    {
        if (Current == Phase.Collect && !CollectionGained(f))
            BeginNormal(f, Phase.RetryNormal);
        else
            Current = Phase.Main;
    }

    private void ObserveCollection(ServantFrame f)
    {
        if (f.Bond >= options.CollectBelow) _waitForThreshold = false;
        if (_collected || _collectionStartedAt is not { } start) return;
        // 普攻开始后仍接收迟到的收契结果。只要曾经达标，后续减契不撤销结果。
        if (Current is not (Phase.Collect or Phase.RetryNormal or Phase.RetryCollect) &&
            f.Time - start > ServantObservation.WeaponWindowMs) return;
        // 按键当帧已满，或其后曾满契（即使战斗线程看到时已减契），都算收契成功。
        if (f.FullBondSince(start) || f.Bond > _bondBeforeCharge + 120)
        {
            _collected = true;
            Pending = false;
        }
    }

    // 小幅增契可取消原地补重击，但专武的 25% 增契本身不能消费 E。
    private bool CollectionGained(ServantFrame f) =>
        _collected || f.Increases > _actionStart.Increases || f.WeaponGainAt > _collectionStartedAt;

    private void Burst(long now, bool lowBond = false)
    {
        _probeWindow = null;
        _sequence.Stop();
        send(Button.Burst, Stroke.Press);
        ExecutionLog?.Invoke(lowBond ? "按下 Q（低契，重置 E）" : "按下 Q（红血保命）");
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
                ExecutionLog?.Invoke(cooldown ? "已确认 Q 进入冷却" : "检测到 Q 动画");
            }
            else if (now - _lastBurst >= 800)
            {
                Current = Phase.Main;
                ExecutionLog?.Invoke("未能确认 Q 释放");
            }
            return Checkpoint.None;
        }
        if (Current == Phase.Recover)
        {
            if (now - _lastBurst < 2000) return Checkpoint.None;
            Current = Phase.Main;
        }

        // 两次试探重击共用窗口，按增契帧的时间判断，不受换动作或后续减契影响。
        bool probeHit = false;
        if (f.WeaponGainAt is { } gain && WeaponAvailable(gain))
        {
            probeHit = _probeWindow is { } window && gain >= window.Start && gain <= window.End;
            bool collecting = Current is Phase.Collect or Phase.RetryNormal or Phase.RetryCollect &&
                gain > _collectionStartedAt;
            if (probeHit || collecting) _weaponAt = gain;
        }
        if (f.Time > _probeWindow?.End) _probeWindow = null;

        ConfirmSkill(f);
        ObserveCollection(f);
        bool canBurst = f.Burst == BurstReadyState.Ready && now - _lastBurst >= 1500;
        // 三次按键共用一次 E 事件。确认和收契从第一次计时，补按间隔从实际发键时刻算。
        if (_remainingSkillPresses > 0)
        {
            if (now - _lastSkill >= 900)
            {
                _remainingSkillPresses = 0; // 长时间暂停或切人后不补发过期按键。
                return Checkpoint.None;
            }
            if (now < _nextSkillPressAt) return Checkpoint.None;
            send(Button.Skill, Stroke.Press);
            _remainingSkillPresses--;
            _nextSkillPressAt = now + SkillPressIntervalMs;
            ExecutionLog?.Invoke(_remainingSkillPresses == 0 ? "按下 E（第 3 次）" : "按下 E（第 2 次）");
            if (Current == Phase.Emergency || f.Red && canBurst)
            {
                Current = Phase.Emergency;
                _since = now;
            }
            return Checkpoint.None;
        }
        if (Current == Phase.Emergency)
        {
            if (now - _since >= 100) Burst(now);
            return Checkpoint.None;
        }

        if (f.Red && canBurst)
        {
            _started = true;
            _awaitOpeningSkill = _skillFromProbe = false;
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
        // 先让红血保命处理。试探命中则松开所有按键，跳过剩余重击、普攻或索敌，直接续 E。
        if (probeHit && Current != Phase.Skill)
            return ProbeSucceeded(now, f);
        // 首次有效读数为低契时跳过开场和开场 check。未知帧仍可起手，不能当成零契。
        if (!_started)
        {
            _started = true;
            Begin(Phase.Opening, f, options.Opening);
        }
        if (Current == Phase.Opening && _actionStart.Bond == null && f.Bond != null)
            _actionStart = f;
        if (Current == Phase.Opening && _actionStart.IsLowBond)
        {
            _sequence.Stop();
            Current = Phase.Main;
            _awaitOpeningSkill = f.Skill == SkillCdState.Unknown;
        }
        // 出战确认可能先于首轮技能推理完成。低契开场无需等两次普攻才处理首个就绪结果。
        if (_awaitOpeningSkill && f.Skill != SkillCdState.Unknown && f.Bond != null)
        {
            _awaitOpeningSkill = false;
            if (Current == Phase.Normal && f.Skill == SkillCdState.Ready) Current = Phase.Main;
        }

        // check 只判断战斗是否结束。续接已决定的 E 时无需再读 E 或等契量恢复。
        if (Current is Phase.OpeningSkill or Phase.Skill)
        {
            // check 的界面切换可能让第一帧契量暂时未知，沿用交接时的有效读数。
            var bond = f.Bond ?? _bondAtCheck;
            _bondAtCheck = null;
            bool collect = (Current == Phase.OpeningSkill && options.CollectOpening) || bond < options.CollectBelow;
            var script = _skillFromProbe ? options.ProbeSkillCharge : options.SkillCharge;
            _skillFromProbe = false;
            if (collect && script?.Invoke() is { } combo)
                return BeginSkillCharge(now, f, combo);
            PressSkill(now);
            if (collect)
                Begin(Phase.Collect, f, ServantScript.Collect);
            else
                BeginNormal(f);
            return Checkpoint.None;
        }

        // 契量暂时不可读时也按脚本完成连招，仍响应红血、回点和暂停。
        if (Current == Phase.Collect && _sequence.IsSkillCharge)
            return RunSkillCharge(now, f);

        // 低契读数晚于 E 到达时，也不等普攻单元结束或 E 冷却确认。
        if (Current == Phase.Normal && !_waitForThreshold &&
            (Pending || _confirmSkill.HasValue && _collectionStartedAt == null) && f.Bond < options.CollectBelow)
        {
            if (Pending && canBurst && LowBondBurst(f))
            {
                Burst(now, lowBond: true);
                return Checkpoint.None;
            }
            Begin(Phase.Collect, f, ServantScript.Collect);
        }

        if (Current == Phase.Collect && _sequence.AttackStartedAt == null)
        {
            // 从第一次 E 按键计时，期间仍可响应红血和取消。重击前重新取基准。
            if (now - _lastSkill < options.ChargeDelayMs) return Checkpoint.None;
            StartCharge(now, f);
            return Checkpoint.None;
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
            if (Current == Phase.Main) BeginNormal(f);
            if (!continuing && Current != Phase.Normal)
            {
                Pause(now);
                return Checkpoint.BondUnavailable;
            }
            if (Current == Phase.Normal) return RunNormal(now, f, canBurst);
            if (!_sequence.Complete(now)) return Checkpoint.None;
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
                if (!TryMainAction(now, f, canBurst))
                    BeginNormal(f);
                break;
            case Phase.Normal:
                // 连续的短普攻单元共用时间窗。检测只读后台结果，不为等契变化暂停动作。
                _normalSince ??= now;
                _quietDue |= f.QuietDuring(_normalSince.Value);
                return RunNormal(now, f, canBurst);
            case Phase.Probe:
                // 只有脚本实际按下左键时才记录。提前命中、暂停后恢复都不会多记一次。
                var previousPress = _sequence.AttackStartedAt;
                bool complete = _sequence.Complete(now);
                if (_sequence.AttackStartedAt != previousPress)
                    ExecutionLog?.Invoke(previousPress == null ? "开始重击（向前试探）" : "开始重击（向后试探）");
                if (!complete) break;
                if (f.Increases > _actionStart.Increases)
                    return ProbeSucceeded(now, f);
                // 不原地等特效。进入高契普攻或低契索敌后，继续接收迟到的专武信号。
                if (_probeWindow is { } probe)
                    _probeWindow = (probe.Start, now + ServantObservation.WeaponWindowMs);
                AfterProbeMiss(now, f);
                break;
            case Phase.High:
                if (f.Decreases > _actionStart.Decreases) return Handoff(Checkpoint.TargetFound, Phase.Skill);
                if (CompleteNormal(now)) return Handoff(Checkpoint.Miss, Phase.Main);
                break;
            case Phase.Search:
            case Phase.Move:
            case Phase.Aim:
            case Phase.Strike:
            case Phase.Evaluate:
                return Search(now, f);
            case Phase.Collect:
            case Phase.RetryCollect:
                if (Current == Phase.RetryCollect && _sequence.AttackStartedAt == null)
                {
                    if (CollectionGained(f)) Current = Phase.Main;
                    else StartCharge(now, f);
                    break;
                }
                if (!_sequence.Complete(now)) break;
                FinishCharge(f);
                break;
            case Phase.RetryNormal:
                if (!CompleteNormal(now)) break;
                // 普攻期间读到迟来的增契，或 E 漏放仍就绪，都不需要再补重击。
                if (CollectionGained(f) || f.Skill == SkillCdState.Ready) Current = Phase.Main;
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
