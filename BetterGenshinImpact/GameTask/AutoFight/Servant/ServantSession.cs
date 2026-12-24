using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>只接管茶包版 TXT 中成对的仆人 attack(秒),check。不调用原版角色特化或改写配置。</summary>
internal sealed class ServantSession : IDisposable
{
    private readonly ServantCheckGate _checksDue;
    private readonly ServantCombat _combat;
    private readonly ServantMonitor _monitor;
    private readonly CancellationTokenSource _stop;
    private readonly object _input = new();
    private readonly Dictionary<CombatCommand, int> _attacks = new();
    private readonly HashSet<CombatCommand> _checks = [];
    private Task? _worker;
    private volatile bool _returned;
    private Checkpoint _checkpoint;
    private bool Stopped => _stop.IsCancellationRequested || AutoFightTask.FightEndTotoly;

    private ServantSession(ServantOptions options, Avatar avatar, CancellationToken token)
    {
        _checksDue = new(options.BeforeCheckMs);
        _combat = new ServantCombat(options, Send);
        _monitor = new ServantMonitor(avatar) { ReadCooldown = true };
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
            double duration = CombatCommand.ParseSeconds(attack.Args[0]) * 1000;
            if (!(duration is >= 1 and <= int.MaxValue)) continue;
            session ??= new(config.CreateServantOptions(message => Logger.LogWarning("{Message}", message)), avatar, token);
            session._attacks[attack] = (int)duration;
            session._checks.Add(check);
        }
        return session;
    }

    public bool IsAttack(CombatCommand command) => _attacks.ContainsKey(command);
    public bool IsCheck(CombatCommand command) => _checks.Contains(command);

    public void InterruptForReturn()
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
        _checksDue.Request();
        if (Stopped || _returned || AutoFightTask.IsReturningToFightPoint) return;
        if (!avatar.TrySwitch(15, false) || Stopped) return;
        long start = Environment.TickCount64;
        _monitor.Invalidate();
        _worker ??= Task.Run(() => _monitor.Run(_stop.Token));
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
                if (now - start >= _attacks[command])
                {
                    lock (_input)
                    {
                        _combat.Timeout(now);
                        _checkpoint = Checkpoint.Timeout;
                    }
                    return;
                }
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
                    if (frame == null || frame.Time <= start) _combat.Pause(now);
                    else
                    {
                        var previous = _combat.Current;
                        _checkpoint = _combat.Tick(now, frame);
                        _monitor.Fast = _combat.FastSampling;
                        _monitor.ReadFacing = _combat.NeedsFacing;
                        _monitor.ReadCooldown = _combat.NeedsCooldown;
                        if (previous != _combat.Current)
                        {
                            if (_combat.Current == Phase.Recover) _monitor.Invalidate();
                            if (_combat.Current is Phase.Normal or Phase.High or Phase.Probe or Phase.Collect or Phase.RetryCollect)
                                _monitor.TrackFrom(frame);
                            Logger.LogDebug("仆人 {From} → {To}，契量 {Bond:F1}%，武器窗口可用 {Available}",
                                previous, _combat.Current, frame.Bond, _combat.WeaponAvailable(now));
                        }
                        if (_checkpoint != Checkpoint.None) return;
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

    // 只在下一条 TXT check 上调用。串行等待，不向外层追加检测，也不跳过尚未完成的交接。
    public async Task<bool> PrepareCheckAsync()
    {
        if (!_checksDue.Take()) return false;
        long earliest = _checksDue.Earliest(Environment.TickCount64);
        while (!Stopped)
        {
            if (AutoFightTask.IsReturningToFightPoint)
            {
                InterruptForReturn();
                earliest = _checksDue.Earliest(Environment.TickCount64);
            }
            else if (Environment.TickCount64 >= earliest)
            {
                _returned = false;
                _checksDue.Started(Environment.TickCount64);
                Logger.LogDebug("仆人 TXT check：{Checkpoint}，续接 {Phase}", _checkpoint, _combat.Current);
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
        _worker?.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}
