using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoPathing;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>只接管茶包版 TXT 中成对的仆人 attack(秒),check。不调用原版角色特化或改写配置。</summary>
internal sealed class ServantSession : IDisposable
{
    private readonly ServantCheckGate _checksDue;
    private readonly int _skipCheckMaxVotes;
    private ServantVotes? _votes;
    private readonly ServantCombat _combat;
    private readonly ServantMonitor _monitor;
    private readonly bool _reuseDetection;
    private readonly long _fightDeadline;
    private readonly CancellationTokenSource _stop;
    private readonly object _input = new();
    private readonly HashSet<CombatCommand> _attacks = [];
    private readonly HashSet<CombatCommand> _checks = [];
    private Task? _worker;
    private long? _waitingSince;
    private long _nextWarning;
    private volatile bool _returned;
    private volatile TaskCompletionSource? _distanceReturn;
    // 普攻让出按键后，后台 MoveTo 可能还没开始。这段时间同样不能执行或跳过 check。
    private bool Returning => AutoFightTask.IsReturningToFightPoint || _distanceReturn?.Task.IsCompletedSuccessfully == true;
    private Checkpoint _checkpoint;
    private Phase _checkFrom;
    private bool Stopped => _stop.IsCancellationRequested || AutoFightTask.FightEndTotoly;

    private ServantSession(ServantOptions options, Avatar avatar, CancellationToken token, int timeoutSeconds)
    {
        _checksDue = new(options.BeforeCheckMs);
        _skipCheckMaxVotes = options.SkipCheckMaxVotes;
        // 外层只能在命令之间检查整场超时。HUD 持续不可读时也必须能退出当前命令。
        _fightDeadline = Environment.TickCount64 + timeoutSeconds * 1000L;
        _combat = new ServantCombat(options, Send, action => Logger.LogInformation("仆人特化 {Action}", action));
        _monitor = new ServantMonitor(avatar, options.CheckActiveAvatar) { ReadCooldown = true };
        _reuseDetection = options.ReuseDetection;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    public static ServantSession? Create(AutoFightParam param, CombatScenes scenes, List<CombatCommand> commands,
        CancellationToken token)
    {
        if (param.ServantConfig is not { ServantEnabled: true } config ||
            !param.FightFinishDetectEnabled || scenes.SelectAvatar("阿蕾奇诺") is not { } avatar) return null;
        ServantSession? session = null;
        for (int i = 0; i + 1 < commands.Count; i++)
        {
            var attack = commands[i];
            var check = commands[i + 1];
            if (attack.Name != avatar.Name || attack.Method != Method.Attack || attack.Args is not { Count: 1 } ||
                check.Name != avatar.Name || check.Method != Method.Check) continue;
            // 保留 attack(10),check 的匹配规则。秒数只用于校验语法，特化不会按秒数交接。
            double seconds = CombatCommand.ParseSeconds(attack.Args[0]);
            if (!double.IsFinite(seconds) || seconds <= 0) continue;
            session ??= new(config.CreateServantOptions(message => Logger.LogWarning("{Message}", message)), avatar, token, param.Timeout);
            session._attacks.Add(attack);
            session._checks.Add(check);
        }
        return session;
    }

    public bool IsAttack(CombatCommand command) => _attacks.Contains(command);
    public bool IsCheck(CombatCommand command) => _checks.Contains(command);

    public void TrackVotes(MultiplayerCoordinator coordinator, string syncKey, Task registration, ServantFightEnd? fightEnd)
    {
        var client = coordinator.Client;
        _votes = new ServantVotes(
            () => !_stop.IsCancellationRequested && registration.IsCompletedSuccessfully && coordinator.OwnsCurrentRoom &&
                  ReferenceEquals(coordinator, PathExecutor.CurrentMultiplayerCoordinator) &&
                  client.IsConnected && client.IsInRoom && !client.IsReconnecting &&
                  coordinator.EffectiveConfig.SharedFightEndQuorumEnabled,
            () => client.QueryFightVotesAsync(syncKey, _stop.Token), fightEnd);
    }

    public bool TeamFinished => _votes?.Finished == true;

    public bool TrySkipCheck()
    {
        if (_votes == null || Stopped || Returning) return false;
        var votes = _votes.CountAt(Environment.TickCount64);
        if (!_checksDue.TrySkip(_checkpoint, votes, _skipCheckMaxVotes)) return false;
        _returned = false;
        Logger.LogInformation("仆人特化 跳过 check（{Reason}，结束票数 {Votes} ≤ {Limit}）",
            ServantCheckGate.Describe(_checkpoint, _checkFrom), votes, _skipCheckMaxVotes);
        return true;
    }

    // 每场只有一个测距循环。请求跨 TXT check 保留，直到普攻交接或回点任务取消。
    public Task WaitForNormalAttackAsync(CancellationToken token)
    {
        lock (_input)
        {
            _distanceReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _distanceReturn.Task.WaitAsync(token);
        }
    }

    public void FinishDistanceReturn()
    {
        lock (_input) _distanceReturn = null;
    }

    private void InterruptForReturn()
    {
        lock (_input)
        {
            _returned = true;
            _checkpoint = _combat.Returned();
            _monitor.Invalidate();
        }
    }

    public void Attack(CombatCommand command, Avatar avatar)
    {
        if (!IsAttack(command)) return;
        _checksDue.Request();
        if (Stopped || _returned || AutoFightTask.IsReturningToFightPoint) return;
        if (!avatar.TrySwitch(15, false) || Stopped) return;
        long start = Environment.TickCount64;
        if (_worker == null)
        {
            Logger.LogInformation("仆人特化已启动，开始检测生命之契");
            _worker = _monitor.StartAsync(_reuseDetection, _stop.Token);
        }
        try
        {
            while (!Stopped)
            {
                long now = Environment.TickCount64;
                if (AutoFightTask.IsReturningToFightPoint || _returned)
                {
                    InterruptForReturn();
                    return;
                }
                if (now >= _fightDeadline) return;
                _votes?.Poll(now);
                if (TeamFinished || Stopped) return;
                if (RunnerContext.Instance.IsSuspend || IsSuspendedByNetwork)
                {
                    lock (_input) _combat.Pause(now);
                    TrySuspend(_stop.Token);
                    _monitor.Invalidate();
                    continue;
                }
                lock (_input)
                {
                    if (Stopped || _returned || AutoFightTask.IsReturningToFightPoint) return;
                    var frame = _monitor.Latest;
                    if (frame?.Time <= start) frame = null;
                    ReportWaiting(now, frame);
                    var previous = _combat.Current;
                    _checkpoint = _combat.Tick(now, frame, _distanceReturn != null);
                    _monitor.Fast = _combat.FastSampling;
                    _monitor.ReadFacing = _combat.NeedsFacing;
                    _monitor.ReadCooldown = _combat.NeedsCooldown;
                    if (previous != _combat.Current)
                    {
                        if (_combat.Current == Phase.Recover) _monitor.Invalidate();
                        Logger.LogDebug("仆人 {From} → {To}，契量 {Bond:F1}%，武器窗口可用 {Available}",
                            previous, _combat.Current, frame?.Bond, _combat.WeaponAvailable(now));
                    }
                    if (_checkpoint != Checkpoint.None)
                    {
                        _checkFrom = previous;
                        if (_checkpoint == Checkpoint.Returned)
                        {
                            _returned = true;
                            _monitor.Invalidate();
                            _distanceReturn!.TrySetResult();
                        }
                        return;
                    }
                }
                _stop.Token.WaitHandle.WaitOne(5);
            }
        }
        finally
        {
            lock (_input) _combat.Pause(Environment.TickCount64);
        }
    }

    private void ReportWaiting(long now, ServantFrame? frame)
    {
        string? reason = frame == null || !frame.Fresh(now) ? "未获取到仆人出战的新画面" :
            frame.HudHidden ? "未识别到游戏主界面" :
            frame.Bond == null ? "生命之契读数不可靠，暂不按契量释放技能" : null;
        if (reason == null)
        {
            _waitingSince = null;
            return;
        }
        _waitingSince ??= now;
        if (now - _waitingSince < 2000 || now < _nextWarning) return;
        Logger.LogWarning("仆人特化：{Reason}，当前阶段 {Phase}", reason, _combat.Current);
        _nextWarning = now + 10000;
    }

    // 仅需实际检查时等待。跳过的交接不经过此处，不改变下次检查的起始时间。
    public async Task<bool> PrepareCheckAsync()
    {
        if (!_checksDue.Take()) return false;
        long earliest = _checksDue.Earliest(Environment.TickCount64);
        while (!Stopped)
        {
            if (Returning)
            {
                if (!_returned) InterruptForReturn();
                earliest = _checksDue.Earliest(Environment.TickCount64);
            }
            else if (Environment.TickCount64 >= earliest)
            {
                _returned = false;
                _checksDue.Started(Environment.TickCount64);
                Logger.LogInformation("仆人特化 执行 check（{Reason}）", ServantCheckGate.Describe(_checkpoint, _checkFrom));
                return true;
            }
            await Task.Delay(15, _stop.Token);
        }
        return false;
    }

    private static void Send(Button button, Stroke stroke)
    {
        var action = button switch
        {
            Button.W => GIActions.MoveForward,
            Button.A => GIActions.MoveLeft,
            Button.S => GIActions.MoveBackward,
            Button.D => GIActions.MoveRight,
            Button.Drop => GIActions.Drop,
            Button.Attack => GIActions.NormalAttack,
            Button.Skill => GIActions.ElementalSkill,
            Button.Burst => GIActions.ElementalBurst,
            _ => throw new ArgumentOutOfRangeException(nameof(button))
        };
        InputHub.Foreground.SimulateAction(action, stroke switch
        {
            Stroke.Down => KeyType.KeyDown,
            Stroke.Up => KeyType.KeyUp,
            _ => KeyType.KeyPress
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _worker?.GetAwaiter().GetResult(); }
        finally { _stop.Dispose(); }
    }
}
