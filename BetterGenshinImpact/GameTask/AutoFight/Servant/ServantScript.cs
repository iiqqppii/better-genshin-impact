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
    public static readonly string Normal = Combo("ws");
    public static readonly string SecondNormal = Combo("ad");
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

    public static Step[] ParseSkillCharge(string script) => Parse(script, allowSkill: true);

    // 只在读取旧配置时拆分四段脚本。不能独立执行的两段保留为完整脚本。
    public static (string First, string Second) MigrateNormal(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return (Normal, SecondNormal);
        var attacks = Regex.Matches(script, @"\bmousedown\b", RegexOptions.IgnoreCase);
        if (attacks.Count == 4)
        {
            int split = attacks[2].Index;
            var first = script[..split].TrimEnd().TrimEnd(',', '，').TrimEnd();
            var second = script[split..];
            try
            {
                Parse(first);
                Parse(second);
                return (first, second);
            }
            catch (FormatException)
            {
                // 如第二次普攻前按下方向键、第三次普攻后才松开。
            }
        }
        return (script, script);
    }

    public static Step[] Parse(string script) => Parse(script, allowSkill: false);

    private static Step[] Parse(string script, bool allowSkill)
    {
        var steps = new List<Step>();
        var held = new HashSet<Button>();
        if (allowSkill)
            script = Regex.Replace(script, @"\bkeypress\s*\(\s*e\s*\)", "keypress(e)", RegexOptions.IgnoreCase);
        foreach (var token in Regex.Split(script.Trim().TrimEnd(',', '，').TrimEnd().ToLowerInvariant(), @"[,，\s]+"))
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

        if (held.Count != 0) throw new FormatException("按键未配对");
        if (!allowSkill && !steps.Any(s => s.Stroke == Stroke.Wait))
            throw new FormatException("动作缺少时长");
        return steps.ToArray();
    }

    private static Button Direction(string key) => Enum.Parse<Button>(key, true);
}

/// <summary>配置组与全局使用各自的快照。E 接重击只在连招开始时读取已应用的脚本。</summary>
internal sealed record ServantOptions(Step[] Opening, Step[] Normal, Step[] SecondNormal, Step[] Search,
    bool CollectOpening, int CollectBelow, double CooldownForBurst, int BeforeCheckMs, int TurnDegrees,
    bool CheckActiveAvatar = true, int ChargeDelayMs = 600, int SkipCheckMaxVotes = 0,
    bool ReuseDetection = false, Func<Step[]?>? SkillCharge = null,
    Func<Step[]?>? ProbeSkillCharge = null, Func<bool>? LogEnabled = null);
