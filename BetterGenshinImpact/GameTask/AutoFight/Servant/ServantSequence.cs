using System;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>逻辑按键与实际按键分离。交接时松开实键，续接时只恢复未结束的按键和剩余等待。</summary>
internal sealed class ServantSequence(Action<Button, Stroke> send)
{
    public enum Progress { Running, BetweenPairs, Completed }

    private readonly HashSet<Button> _held = [];
    private Step[] _steps = [];
    private int _index;
    private long _remaining;
    private long? _last;
    private bool _paused;
    private int _normalHits;
    public long? AttackStartedAt { get; private set; }
    public int SkillPresses { get; private set; }
    public bool IsSkillCharge { get; private set; }
    public bool IncludesSkill { get; private set; }

    public void Start(Step[] steps, bool skillCharge = false)
    {
        Stop();
        _steps = steps;
        IsSkillCharge = skillCharge;
        IncludesSkill = skillCharge && Array.Exists(steps, s => s.Button == Button.Skill);
    }

    public void Pause(long now)
    {
        if (_paused) return;
        AdvanceClock(now);
        _paused = true;
        foreach (var button in _held) send(button, Stroke.Up);
        _last = null;
    }

    public void Stop()
    {
        if (!_paused)
            foreach (var button in _held) send(button, Stroke.Up);
        _held.Clear();
        _steps = [];
        _index = 0;
        _remaining = 0;
        AttackStartedAt = null;
        SkillPresses = 0;
        _normalHits = 0;
        IsSkillCharge = false;
        IncludesSkill = false;
        _last = null;
        _paused = false;
    }

    private void AdvanceClock(long now)
    {
        if (_last.HasValue) _remaining -= now - _last.Value;
        _last = now;
    }

    public bool Complete(long now) => Advance(now, false) == Progress.Completed;

    public Progress AdvanceNormal(long now) => Advance(now, true);

    private Progress Advance(long now, bool checkPairs)
    {
        AdvanceClock(now);
        if (_paused)
        {
            _paused = false;
            foreach (var button in _held) send(button, Stroke.Down);
        }

        if (_remaining > 0) return Progress.Running;
        while (_index < _steps.Length)
        {
            var step = _steps[_index];
            // 前两次普攻的移步和等待也跑完后，在第三次点击前让战斗逻辑检查一次。
            if (checkPairs && step is { Button: Button.Attack, Stroke: Stroke.Down or Stroke.Press })
            {
                if (_normalHits == 2)
                {
                    _normalHits = 0;
                    return Progress.BetweenPairs;
                }
                _normalHits++;
            }
            _index++;
            if (step.Stroke == Stroke.Wait)
            {
                _remaining = step.Duration;
                return Progress.Running;
            }
            if (step.Stroke == Stroke.Down) _held.Add(step.Button);
            if (step is { Button: Button.Attack, Stroke: Stroke.Down }) AttackStartedAt = now;
            // 同一轮按下又松开只是点击，不能启动收契判定或失败补招。
            if (step is { Button: Button.Attack, Stroke: Stroke.Up } && AttackStartedAt == now)
                AttackStartedAt = null;
            send(step.Button, step.Stroke);
            if (step is { Button: Button.Skill, Stroke: Stroke.Press })
            {
                SkillPresses++;
                AttackStartedAt = null; // E 前的普通点击不计入收契重击。
            }
            if (step.Stroke == Stroke.Up) _held.Remove(step.Button);
        }
        return Progress.Completed;
    }
}

internal static class ServantSearch
{
    // 小地图为图像坐标系，从右向下顺时针；W 沿视野扇形方向。
    private static readonly Button[][] Directions =
    [
        [Button.W], [Button.W, Button.D], [Button.D], [Button.S, Button.D],
        [Button.S], [Button.S, Button.A], [Button.A], [Button.W, Button.A]
    ];

    public static Step[] ReverseMove(Facing facing)
    {
        var sector = (int)Math.Round((facing.Arrow + 180 - facing.Camera) / 45);
        var keys = Directions[(sector % 8 + 8) % 8];
        var steps = new List<Step>();
        foreach (var key in keys) steps.Add(new(Stroke.Down, key));
        steps.Add(new(Stroke.Wait, default, 150));
        steps.Add(new(Stroke.Press, Button.Drop));
        foreach (var key in keys) steps.Add(new(Stroke.Up, key));
        steps.Add(new(Stroke.Wait, default, 150));
        return steps.ToArray();
    }

    public static bool Turned(double before, double after, int minimum) =>
        Math.Abs(Math.IEEERemainder(after - before, 360)) >= minimum;
}
