using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Simulator.Extensions;
using static BetterGenshinImpact.Core.Simulator.Extensions.GIActions;
using static BetterGenshinImpact.Core.Simulator.Extensions.KeyType;

namespace BetterGenshinImpact.GameTask.AutoFight;

// 单元只控制方向键、左键和等待。外层 TXT 和特化策略负责技能、命中判定与战斗检查。
internal sealed class ArlecchinoActionScript
{
    public const string DefaultSearch =
        "keydown(w),keydown(d),wait(0.15),mousedown,wait(0.45),keyup(w),keyup(d),mouseup,wait(0.1),"
        + "keydown(a),keydown(w),wait(0.15),mousedown,wait(0.45),keyup(a),keyup(w),mouseup,wait(0.1),"
        + "keydown(a),keydown(s),wait(0.15),mousedown,wait(0.45),keyup(a),keyup(s),mouseup,wait(0.1),"
        + "attack(0.2),wait(0.1),s(0.05),wait(0.1),"
        + "keydown(s),wait(0.1),mousedown,wait(0.45),keyup(s),mouseup,wait(0.1),"
        + "keydown(s),keydown(d),wait(0.15),mousedown,wait(0.45),keyup(s),keyup(d),mouseup,wait(0.1),"
        + "keydown(w),wait(0.15),mousedown,wait(0.45),keyup(w),mouseup,wait(0.1)";
    public const string DefaultNormal = "mousedown,wait(0.01),mouseup,wait(0.3),keydown(w),wait(0.13),keyup(w),wait(0.05)";

    internal readonly record struct Step(GIActions Key, KeyType Type, int WaitMs = 0, bool IsCharge = false, int TapCount = 0);
    private readonly Step[] _steps;
    public ReadOnlySpan<Step> Steps => _steps;

    public static readonly ArlecchinoActionScript Search = new(DefaultSearch);
    public static readonly ArlecchinoActionScript Normal = new(DefaultNormal);
    public static readonly ArlecchinoActionScript Charge = new("mousedown,wait(0.45),mouseup");

    // 每场开局解析一次。整段通过校验后才能执行，错误只影响当前单元。
    public static ArlecchinoActionScript Parse(string? script, ArlecchinoActionScript fallback, Action<string> reportError)
    {
        if (string.IsNullOrWhiteSpace(script)) return fallback;
        try { return new(script); }
        catch (FormatException ex)
        {
            reportError(ex.Message);
            return fallback;
        }
    }

    private ArlecchinoActionScript(string script)
    {
        var steps = new List<Step>();
        var held = new HashSet<GIActions>();
        var attacked = false;
        var waited = false;
        var mouseDown = -1;
        long holdMs = 0;
        var position = 0;
        foreach (var token in Regex.Split(script.ToLowerInvariant(), @"[\s,，;；]+"))
        {
            if (token.Length == 0) continue;
            position++;
            var command = Regex.Match(token, @"^([a-z]+)(?:\(([^()]*)\))?$");
            var name = command.Groups[1].Value;
            var arg = command.Groups[2].Value;
            if (name is "wait" or "attack" or "w" or "a" or "s" or "d")
            {
                if (!decimal.TryParse(arg, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
                    seconds < 0.001m || seconds > int.MaxValue / 1000m)
                    throw new FormatException($"第 {position} 个动作「{token}」的时长无效，请填写秒数");
                var ms = (int)decimal.Round(seconds * 1000, MidpointRounding.AwayFromZero);
                waited = true;
                if (name == "attack")
                {
                    if (mouseDown >= 0) throw new FormatException($"第 {position} 个动作「{token}」前请先松开左键");
                    // 与茶包版 TXT 的 AttackCore 一致，含第 0 毫秒的点击。只存次数，避免展开长脚本。
                    steps.Add(new(NormalAttack, KeyPress, TapCount: ms / 200 + 1));
                    attacked = true;
                    continue;
                }
                if (name == "wait")
                    steps.Add(new(default, default, ms));
                else
                {
                    var direction = Direction(name);
                    if (held.Contains(direction)) throw new FormatException($"第 {position} 个动作「{token}」的方向键已经按下");
                    steps.Add(new(direction, KeyDown));
                    steps.Add(new(default, default, ms));
                    steps.Add(new(direction, KeyUp));
                }
                if (mouseDown >= 0) holdMs += ms;
                continue;
            }

            GIActions Direction(string keyName) => keyName switch
            {
                "w" => MoveForward, "a" => MoveLeft, "s" => MoveBackward, "d" => MoveRight,
                _ => throw new FormatException($"第 {position} 个动作「{token}」需要指定一个 WASD 方向键")
            };

            var key = name switch
            {
                "mousedown" or "mouseup" when arg is "" or "left" => NormalAttack,
                "keydown" or "keyup" => Direction(arg),
                _ => throw new FormatException($"无法识别第 {position} 个动作「{token}」")
            };
            var down = name is "keydown" or "mousedown";
            if (down ? !held.Add(key) : !held.Remove(key))
                throw new FormatException($"第 {position} 个动作「{token}」与此前的按键状态不符");
            if (key == NormalAttack)
            {
                if (down)
                {
                    attacked = true;
                    mouseDown = steps.Count;
                    holdMs = 0;
                }
                else
                {
                    // 索敌可能中途松键。按脚本中这次左键的计划时长区分重击与点按。
                    steps[mouseDown] = steps[mouseDown] with { IsCharge = holdMs >= 300 };
                    mouseDown = -1;
                }
            }
            steps.Add(new(key, down ? KeyDown : KeyUp));
        }

        if (held.Count != 0) throw new FormatException("请用 mouseup 或 keyup 松开所有按键");
        if (!attacked || !waited) throw new FormatException("单元至少需要一次攻击和非零的动作时长");
        _steps = steps.ToArray();
    }
}
