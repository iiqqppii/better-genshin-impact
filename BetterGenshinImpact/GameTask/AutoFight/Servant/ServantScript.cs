using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal enum Button { W, A, S, D, Attack, Skill, Burst, Drop }
internal enum Stroke { Press, Down, Up, Wait }
internal readonly record struct Step(Stroke Stroke, Button Button, int Duration = 0);

internal static class ServantScript
{
    private static string Combo(string directions) => string.Join(",\n", directions.Select(d =>
        $"mousedown,wait(0.01),mouseup,wait(0.3),keydown({d}),wait(0.13),keyup({d}),wait(0.05)"));

    public static readonly string Opening = Combo("wsd");
    public static readonly string Normal = Combo("wsad");
    public const string Search = "mousedown,wait(0.01),mouseup,wait(0.3)";
    private const string Charge = "mousedown,wait(0.45),mouseup,wait(0.15)";
    public static readonly Step[] Collect = Parse(Charge);
    public static readonly Step[] Probe = Parse(
        "keydown(w),wait(0.2),mousedown,wait(0.45),keyup(w),mouseup,wait(0.1)," +
        "keydown(s),wait(0.15),mousedown,wait(0.45),keyup(s),mouseup,wait(0.15)");

    public static Step[] Load(string name, string? script, string fallback, Action<string> warn)
    {
        try { return Parse(script ?? ""); }
        catch (FormatException ex)
        {
            warn($"仆人{name}脚本为空或语法错误，使用默认动作（{ex.Message}）");
            return Parse(fallback);
        }
    }

    public static string DefaultSkillCharge(int delayMs)
    {
        // 旧设置从第一次按 E 开始计时，前两段等待共占 200ms。
        var remaining = delayMs > 200
            ? FormattableString.Invariant($"wait({(delayMs - 200) / 1000d:0.###}),")
            : "";
        return $"keypress(E),wait(0.1),keypress(E),wait(0.1),keypress(E),{remaining}\n{Charge}";
    }

    public static Step[] ParseSkillCharge(string script)
    {
        var steps = Parse(script, allowSkill: true);
        if (steps[0].Button != Button.Skill)
            throw new FormatException("请以 keypress(E) 开始");
        int down = Array.FindIndex(steps, s => s is { Button: Button.Attack, Stroke: Stroke.Down });
        if (down < 0) throw new FormatException("请用 mousedown、wait(秒)、mouseup 设置重击");
        int up = Array.FindIndex(steps, down, s => s is { Button: Button.Attack, Stroke: Stroke.Up });
        if (!steps[down..up].Any(s => s.Stroke == Stroke.Wait))
            throw new FormatException("按下和松开鼠标之间需要等待");
        if (Array.Exists(steps, s => s is { Button: Button.Attack, Stroke: Stroke.Press }) ||
            Array.FindIndex(steps, down + 1, s => s.Button == Button.Skill ||
                s is { Button: Button.Attack, Stroke: Stroke.Down }) >= 0)
            throw new FormatException("可连续按多次 E，然后接一次重击");
        return steps;
    }

    public static Step[] Parse(string script) => Parse(script, allowSkill: false);

    private static Step[] Parse(string script, bool allowSkill)
    {
        var steps = new List<Step>();
        var held = new HashSet<Button>();
        foreach (var token in Regex.Split(script.Trim().ToLowerInvariant(), @"[,，\s]+"))
        {
            if (allowSkill && token == "keypress(e)")
            {
                steps.Add(new(Stroke.Press, Button.Skill));
                continue;
            }
            var match = Regex.Match(token, @"^(?:mouse(down|up)|key(down|up)\(([wasd])\)|(attack|wait|[wasd])\(([0-9]+(?:\.[0-9]+)?)\))$");
            if (!match.Success) throw new FormatException(token);
            var args = match.Groups;
            if (args[1].Success || args[2].Success)
            {
                var button = args[1].Success ? Button.Attack : Direction(args[3].Value);
                bool down = args[1].Value == "down" || args[2].Value == "down";
                if (!(down ? held.Add(button) : held.Remove(button))) throw new FormatException(token);
                steps.Add(new(down ? Stroke.Down : Stroke.Up, button));
                continue;
            }

            if (!double.TryParse(args[5].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var s)
                || s < 0.001 || s > 60) throw new FormatException(token);
            int ms = (int)Math.Round(s * 1000);
            string action = args[4].Value;
            if (action == "wait")
                steps.Add(new(Stroke.Wait, default, ms));
            else if (action == "attack")
            {
                if (held.Contains(Button.Attack)) throw new FormatException(token);
                for (; ms > 0; ms -= 200)
                {
                    steps.Add(new(Stroke.Press, Button.Attack));
                    steps.Add(new(Stroke.Wait, default, Math.Min(ms, 200)));
                }
            }
            else
            {
                var button = Direction(action);
                if (held.Contains(button)) throw new FormatException(token);
                steps.Add(new(Stroke.Down, button));
                steps.Add(new(Stroke.Wait, default, ms));
                steps.Add(new(Stroke.Up, button));
            }
        }

        if (held.Count != 0 || !steps.Any(s => s.Stroke == Stroke.Wait))
            throw new FormatException("按键未配对或动作缺少时长");
        return steps.ToArray();
    }

    private static Button Direction(string key) => Enum.Parse<Button>(key, true);
}

/// <summary>配置组与全局使用各自的快照。E 接重击只在连招开始时读取已应用的脚本。</summary>
internal sealed record ServantOptions(Step[] Opening, Step[] Normal, Step[] Search,
    bool CollectOpening, int CollectBelow, double CooldownForBurst, int BeforeCheckMs, int TurnDegrees,
    bool CheckActiveAvatar = true, int ChargeDelayMs = 600, int SkipCheckMaxVotes = 0,
    bool ReuseDetection = false, Func<Step[]?>? SkillCharge = null);
