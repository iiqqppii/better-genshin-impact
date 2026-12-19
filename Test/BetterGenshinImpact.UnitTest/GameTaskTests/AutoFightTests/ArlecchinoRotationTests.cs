using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using Xunit;
using OpenCvSharp;
using static BetterGenshinImpact.Core.Simulator.Extensions.GIActions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class ArlecchinoRotationTests
{
    private const long Start = 20000;
    private static readonly GIActions[] ProbeInputs =
        { NormalAttack, NormalAttack, MoveForward, NormalAttack, MoveForward };

    // 每次等待推进到下一帧或动作截止时间。记录真实决策层发出的按键，不启动游戏或读系统时钟。
    private sealed class Combat(bool freshFight = false, string? search = null, string? normal = null) : IArlecchinoCombat
    {
        private readonly ArlecchinoActionScript? _search = search == null ? null :
            ArlecchinoActionScript.Parse(search, ArlecchinoActionScript.Search, message => throw new Exception(message));
        private readonly ArlecchinoActionScript? _normal = normal == null ? null :
            ArlecchinoActionScript.Parse(normal, ArlecchinoActionScript.Normal, message => throw new Exception(message));
        private readonly SortedDictionary<long, Action> _events = new();
        private readonly HashSet<GIActions> _held = new();
        private ArlecchinoRotation _rotation = null!;
        internal readonly List<(long At, GIActions Action, KeyType Type)> Inputs = new();
        // 专测某一单元时从开场三次普攻之后开始。freshFight 使用生产环境的初始状态。
        internal readonly ArlecchinoFightState State = freshFight ? new() :
            new() { Opening = false, OpeningNormalsRemaining = 0, NormalSince = Start };
        internal ArlecchinoReading Frame = new()
        {
            Bond = 100, ChangedAt = Start, Skill = SkillCdState.Cooldown, Cooldown = 8
        };
        internal Func<bool>? OnCheck;
        internal Action? BeforeOpen;
        internal int PreCheckDelayMs = 400;
        internal bool PendingFrame;
        internal string? CheckReason => _rotation.CheckReason;
        internal bool ConfirmBurst = true;
        internal int Checks;
        internal GIActions[] Pressed => Inputs.Where(i => i.Type != KeyType.KeyUp).Select(i => i.Action).ToArray();

        public long Now { get; private set; } = Start;
        public bool Fast { get; set; }
        public bool Stopped { get; set; }
        public ArlecchinoReading Read() => Frame with
        {
            SkillAt = Now, BurstAt = Now, StableFrameAt = Frame.Bond.HasValue && !PendingFrame ? Now : 0
        };

        internal void After(int ms, Action action) => _events.Add(Now + ms, action);

        internal void ChangeBond(double delta)
        {
            Frame = Frame with
            {
                Bond = Frame.Bond + delta,
                Increases = Frame.Increases + (delta > 0 ? 1 : 0),
                Decreases = Frame.Decreases + (delta < 0 ? 1 : 0),
                IncreasedAt = delta > 0 ? Now : Frame.IncreasedAt,
                ChangedAt = Now
            };
        }

        public void WaitForUpdate(int milliseconds)
        {
            Assert.True(milliseconds > 0 && Now < Start + 30000, "策略未在预期时间内完成");
            var until = Now + milliseconds;
            if (_events.Count > 0 && _events.First().Key <= until)
            {
                var (at, update) = _events.First();
                _events.Remove(at);
                Now = at;
                update();
            }
            else Now = until;
        }

        public void Input(GIActions action, KeyType type)
        {
            Inputs.Add((Now, action, type));
            if (type == KeyType.KeyDown) Assert.True(_held.Add(action));
            if (type == KeyType.KeyUp) Assert.True(_held.Remove(action));
            if (type != KeyType.KeyPress) return;
            Assert.Empty(_held);
            if (action == ElementalSkill && Frame.Skill == SkillCdState.Ready)
                Frame = Frame with { Skill = SkillCdState.Cooldown, Cooldown = 30 };
            if (action == ElementalBurst && ConfirmBurst)
                Frame = Frame with { Red = false, QReady = false, Skill = SkillCdState.Ready, Cooldown = 0 };
        }

        public bool CheckFinished()
        {
            Assert.Empty(_held);
            using var check = _rotation.TryBeginCheck();
            if (check == null) return false;
            if (!_rotation.PrepareCheck(PreCheckDelayMs)) return false;
            Assert.Empty(_held);
            BeforeOpen?.Invoke();
            if (!_rotation.TryStartCheck()) return false;
            Checks++;
            var before = Inputs.Count;
            var finished = OnCheck?.Invoke() ?? false;
            Assert.Equal(before, Inputs.Count);
            return finished;
        }

        internal void SkipTxtAction() => _rotation.BeginTxtAction();
        internal bool NeedsEndCheck => _rotation.NeedsEndCheck;
        internal bool AwaitingTxtCheck => _rotation.AwaitingTxtCheck;
        internal bool ActionCompleted => _rotation.ActionCompleted;

        // 相邻的 attack 和 check 按两条 TXT 指令执行。每次进入 attack 都复用同场策略。
        internal void RunPaired(int duration = 0) => Run(duration, checkFollows: true);

        internal void RunTxtCheck()
        {
            using var input = State.TryBeginCommand();
            Assert.NotNull(input);
            var finished = CheckFinished();
            var before = Inputs.Count;
            _rotation.CompleteTxtCheck(finished);
            Assert.Equal(before, Inputs.Count); // 下一条 attack 才能执行后续动作
            Assert.False(AwaitingTxtCheck);
            Assert.Empty(_held);
        }

        internal void Run(int duration = 0, int collect = 60, int threshold = 5, bool checkFollows = false)
        {
            using var input = State.TryBeginCommand();
            Assert.NotNull(input);
            if (!checkFollows || _rotation == null)
                _rotation = new ArlecchinoRotation(this, State, collect, threshold, _search, _normal);
            _rotation.BeginTxtAction(checkFollows);
            try { _rotation.Run(duration); }
            finally
            {
                Assert.Empty(_held);
                Assert.False(Fast);
            }
        }
    }

    [Fact]
    public void RepeatingTenSecondTxtPairWithoutEnemiesResumesAtEachCheckPoint()
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = 0, Skill = SkillCdState.Ready };
        var reasons = new List<string?>();
        game.OnCheck = () =>
        {
            reasons.Add(game.CheckReason);
            game.WaitForUpdate(250);
            return game.Checks == 3;
        };

        game.RunPaired(10000);
        Assert.Equal(Start + 1470 + 4800, game.Now); // 开场三次普攻，整轮索敌
        Assert.Empty(reasons);
        game.RunTxtCheck();

        var second = game.Now;
        game.Inputs.Clear();
        game.RunPaired(10000);
        Assert.Equal(second + 490 + 1530, game.Now); // 补一次普攻，然后探测 E
        Assert.Equal(new[] { NormalAttack, MoveForward }.Concat(ProbeInputs), game.Pressed);
        Assert.Single(reasons);
        game.RunTxtCheck();

        var third = game.Now;
        game.Inputs.Clear();
        game.RunPaired(10000);
        Assert.Equal(third + 4800, game.Now); // 直接重新索敌
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Take(3));
        Assert.Equal(2, reasons.Count);
        game.RunTxtCheck();
        Assert.Equal(new[] { "整轮索敌未命中", "E 就绪，重击和两次普攻后契量未变", "整轮索敌未命中" }, reasons);
        game.Inputs.Clear();
        game.RunPaired(10000);
        Assert.Empty(game.Inputs);
    }

    [Fact]
    public void TxtSearchMissYieldsBeforeAnyCheckInputThenResumesWithOneNormal()
    {
        var game = new Combat(freshFight: true, search: "keydown(a),mousedown,wait(0.45),mouseup,keyup(a)");
        game.Frame = game.Frame with { Bond = 0, Skill = SkillCdState.Ready };
        game.RunPaired(10000);
        Assert.Equal(Start + 3 * 490 + 450, game.Now);
        Assert.Equal(0, game.Checks);
        Assert.True(game.AwaitingTxtCheck);
        Assert.False(game.ActionCompleted);
        Assert.False(game.NeedsEndCheck);
        Assert.Equal("整轮索敌未命中", game.CheckReason);
        Assert.Equal(new[] { NormalAttack, MoveForward, NormalAttack, MoveForward, NormalAttack, MoveForward,
            MoveLeft, NormalAttack }, game.Pressed);

        game.Inputs.Clear();
        game.RunTxtCheck();
        Assert.Equal(1, game.Checks);
        Assert.Equal(new[] { NormalAttack }, game.Pressed); // 消除重击后摇的补攻留给 TXT check
        game.Inputs.Clear();
        game.RunPaired();
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
        Assert.Null(game.State.WeaponAt);
        game.Inputs.Clear();
        game.RunPaired(10000);
        Assert.Equal(ProbeInputs, game.Pressed); // 普攻续接只消费一次，E 就绪流程随后恢复
        Assert.True(game.AwaitingTxtCheck);
        Assert.Equal(1, game.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TxtSearchDecreaseCastsOnNextAttackOnlyIfFightContinues(bool finished)
    {
        var game = new Combat { OnCheck = () => finished };
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 200, Skill = SkillCdState.Ready };
        game.After(220, () => game.ChangeBond(-7));
        game.RunPaired(10000);
        Assert.Equal(Start + 220, game.Now);
        Assert.Equal("索敌减契", game.CheckReason);
        Assert.Equal(0, game.Checks);
        Assert.Equal(3, game.Inputs.Count(i => i.Type == KeyType.KeyUp && i.At == game.Now));
        game.RunTxtCheck();
        Assert.Equal(1, game.Checks);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
        game.Inputs.Clear();
        var resumed = game.Now;
        game.RunPaired();
        if (finished)
        {
            Assert.Empty(game.Inputs);
            Assert.Null(game.State.PendingSkillAt);
        }
        else
        {
            Assert.Equal(new[] { ElementalSkill }, game.Pressed);
            Assert.Equal(Start + 220, game.State.WeaponAt);
            Assert.Equal(resumed, game.State.PendingSkillAt);
        }
    }

    [Fact]
    public void TxtProbeMissWaitsForHudAndSearchesInsteadOfRepeatingReadySkillProbe()
    {
        var game = new Combat(search: "keydown(a),mousedown,wait(0.45),mouseup,keyup(a)");
        game.Frame = game.Frame with { Bond = 0, Skill = SkillCdState.Ready };
        game.RunPaired(10000);
        Assert.Equal(Start + 1530, game.Now);
        Assert.Equal(ProbeInputs, game.Pressed);
        Assert.True(game.AwaitingTxtCheck);
        Assert.Equal(0, game.Checks);
        game.OnCheck = () =>
        {
            game.ChangeBond(25); // 按 L 后的变化不能算作重击命中
            game.Frame = game.Frame with { Bond = null, HudHidden = true };
            return false;
        };
        game.RunTxtCheck();
        Assert.Equal(ProbeInputs, game.Pressed);
        Assert.Equal(1, game.Checks);
        game.Inputs.Clear();
        var resumed = game.Now;
        game.After(90, () => game.Frame = game.Frame with { Bond = 25, HudHidden = false });
        game.After(270, () => game.ChangeBond(25));
        game.RunPaired(100);
        Assert.Equal(new[] { MoveLeft, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.Equal(resumed + 270, game.State.WeaponAt);
        Assert.Equal(game.State.WeaponAt, game.State.PendingSkillAt);
    }

    [Theory]
    [InlineData(-7)]
    [InlineData(25)]
    public void TxtProbeLateHitBeforePartyKeyCancelsCheckAndDefersSkillUntilNextAttack(int delta)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.RunPaired(10000);
        Assert.True(game.AwaitingTxtCheck);
        var hit = game.Now + 120;
        game.After(120, () => game.ChangeBond(delta));
        game.RunTxtCheck();
        Assert.Equal(0, game.Checks);
        Assert.Equal(ProbeInputs, game.Pressed);
        game.Inputs.Clear();
        game.RunPaired();
        Assert.Equal(new[] { ElementalSkill }, game.Pressed);
        if (delta > 0) Assert.Equal(hit, game.State.WeaponAt);
        else Assert.Null(game.State.WeaponAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TxtStallResumesSearchUnlessBondChangedBeforePartyKey(bool changed)
    {
        var game = new Combat();
        game.State.NormalSince = Start - 1500;
        game.Frame = game.Frame with { ChangedAt = Start - 1500 };
        game.RunPaired(10000);
        Assert.Empty(game.Inputs);
        Assert.Equal(0, game.Checks);
        Assert.True(game.AwaitingTxtCheck);
        if (changed) game.BeforeOpen = () => game.ChangeBond(-7);
        game.RunTxtCheck();
        Assert.Equal(changed ? 0 : 1, game.Checks);
        Assert.Empty(game.Inputs);
        if (!changed) game.After(220, () => game.ChangeBond(25));
        game.RunPaired();
        Assert.Equal(changed ? new[] { NormalAttack, MoveForward } :
            new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
    }

    [Fact]
    public void TxtCheckAfterBurstResumesWithSkillInsteadOfProbingAgain()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = 20, QReady = true };
        game.State.WeaponAt = Start - 1000;
        game.RunPaired(10000);
        Assert.Equal(new[] { ElementalBurst, NormalAttack }, game.Pressed);
        Assert.Equal(0, game.Checks);
        Assert.Equal("Q 后重击未增契", game.CheckReason);
        game.RunTxtCheck();
        Assert.Equal(1, game.Checks);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
        game.Inputs.Clear();
        game.RunPaired();
        Assert.Equal(new[] { ElementalSkill }, game.Pressed);
        Assert.NotNull(game.State.PendingSkillAt);
    }

    [Fact]
    public void TxtTimedAttackCanCheckOnceAndCoalescesNearbyExplicitCheck()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = 0 };
        game.RunPaired(10000);
        Assert.True(game.ActionCompleted);
        Assert.False(game.AwaitingTxtCheck);
        Assert.Equal(0, game.Checks);
        game.RunTxtCheck();
        Assert.Equal(1, game.Checks);
        game.Inputs.Clear();
        game.RunPaired();
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
        game.RunTxtCheck();
        Assert.Equal(1, game.Checks);
    }

    [Fact]
    public async Task DistanceReturnDiscardsPendingSkillAfterTxtCheck()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(220, () => game.ChangeBond(-7));
        game.RunPaired(10000);
        game.RunTxtCheck();
        using (await game.State.BeginDistanceReturnAsync(CancellationToken.None))
            game.ChangeBond(25);
        game.Inputs.Clear();
        var resumed = game.Now;
        game.After(310, () => game.ChangeBond(25));
        game.RunPaired();
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.Equal(resumed + 310, game.State.WeaponAt);
    }

    [Fact]
    public void CustomOpeningUsesThreeNormalUnitsThenConsecutiveDirectionalChargesUntilHit()
    {
        var game = new Combat(freshFight: true,
            normal: "MouseDown，wait(0.02),mouseup\nkeydown(a),wait(0.08),keyup(a)",
            search: "keydown(s),mousedown,wait(0.22),mouseup,keyup(s)\n" +
                    "keydown(W),keydown(D),mousedown,wait(0.59),mouseup,keyup(D),keyup(W)");
        game.After(577, () => game.ChangeBond(25));
        game.Run();
        Assert.Equal(new[]
        {
            NormalAttack, MoveLeft, NormalAttack, MoveLeft, NormalAttack, MoveLeft,
            MoveBackward, NormalAttack, MoveForward, MoveRight, NormalAttack, ElementalSkill
        }, game.Pressed);
        Assert.Equal(new long[] { 0, 20, 100, 120, 200, 220, 300, 300, 520, 520, 520, 577 },
            game.Inputs.Where(i => i.Type != KeyType.KeyUp).Select(i => i.At - Start));
        Assert.Equal(Start + 577, game.State.WeaponAt);
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CustomSearchReleasesEveryKeyBeforeCheckAndAwaitsItsResult(bool finished)
    {
        var game = new Combat(search: "keydown(s) keydown(d) mousedown wait(0.7) mouseup keyup(d) keyup(s) mousedown wait(0.01) mouseup");
        game.State.Opening = true;
        game.After(70, () => game.ChangeBond(-7));
        game.OnCheck = () =>
        {
            Assert.Null(game.State.TryBeginCommand());
            Assert.Equal(new[] { MoveBackward, MoveRight, NormalAttack, NormalAttack }, game.Pressed);
            Assert.Equal(3, game.Inputs.Count(i => i.Type == KeyType.KeyUp && i.At == Start + 70));
            Assert.Equal((Start + 220, NormalAttack, KeyType.KeyDown), game.Inputs[^2]);
            Assert.Equal((Start + 320, NormalAttack, KeyType.KeyUp), game.Inputs.Last());
            Assert.Equal(Start + 720, game.Now);
            game.WaitForUpdate(100);
            game.WaitForUpdate(150);
            return finished;
        };
        game.Run();
        Assert.Equal(1, game.Checks);
        if (finished) Assert.Equal(4, game.Pressed.Length);
        else Assert.Equal((Start + 970, ElementalSkill, KeyType.KeyPress), game.Inputs.Last());
    }

    [Fact]
    public void LateIncreaseDuringPreCheckDelayReplacesEarlierDecreaseTime()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(220, () => game.ChangeBond(-7));
        game.After(370, () => game.ChangeBond(25));
        game.OnCheck = () =>
        {
            game.WaitForUpdate(100);
            return false;
        };
        game.Run();
        Assert.Equal(Start + 370, game.State.WeaponAt);
        Assert.Equal((Start + 970, ElementalSkill, KeyType.KeyPress), game.Inputs.Last());
    }

    [Fact]
    public void RedBloodDuringCheckWaitsForResultBeforeBurst()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(250, () => game.ChangeBond(-7));
        game.After(1000, () => game.Frame = game.Frame with { Red = true, QReady = true });
        game.After(1300, () => game.Stopped = true);
        game.OnCheck = () =>
        {
            game.WaitForUpdate(100);
            game.WaitForUpdate(200);
            game.WaitForUpdate(50);
            return false;
        };
        game.Run();
        Assert.Single(game.Inputs.Where(i => i.Type == KeyType.KeyPress));
        Assert.Equal((Start + 1250, ElementalBurst, KeyType.KeyPress), game.Inputs.Last());
    }

    [Fact]
    public void HiddenHudAfterCheckDoesNotAddAnExtraWaitOrCast()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(250, () => game.ChangeBond(-7));
        game.OnCheck = () =>
        {
            game.WaitForUpdate(300);
            game.Frame = game.Frame with { Bond = null, HudHidden = true };
            return false;
        };
        game.Run();
        Assert.Equal(Start + 1200, game.Now);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
    }

    [Fact]
    public void RedBloodInterruptsCustomNormalBeforeBurst()
    {
        var game = new Combat(normal: "keydown(a),mousedown,wait(0.6),mouseup,keyup(a),mousedown,wait(0.01),mouseup");
        game.After(90, () => game.Frame = game.Frame with { Red = true, QReady = true });
        game.After(120, () => game.Stopped = true);
        game.Run(10000);
        Assert.Equal(new[] { MoveLeft, NormalAttack, ElementalBurst }, game.Pressed);
        Assert.Equal((Start + 90, ElementalBurst, KeyType.KeyPress), game.Inputs.Last());
    }

    [Theory]
    [InlineData("attack")]
    [InlineData("attack(-1)")]
    [InlineData("attack(0.2),s(0)")]
    [InlineData("mousedown,attack(0.2),mouseup")]
    [InlineData("keydown(s),s(0.05),keyup(s),attack(0.2)")]
    [InlineData("wd charge")]
    [InlineData("charge(0.45)")]
    [InlineData("mousedown,wait(0.1),mouseup,check")]
    [InlineData("mousedown,wait(0.1),mouseup,e")]
    [InlineData("mousedown,wait(0.1),mouseup,q")]
    [InlineData("keydown(a),mousedown,wait(0.1),mouseup")]
    [InlineData("mousedown,wait(0.1),mouseup,mouseup")]
    [InlineData("keydown(x),mousedown,wait(0.1),mouseup,keyup(x)")]
    [InlineData("wait(0.3)")]
    [InlineData("mousedown mouseup")]
    [InlineData("mousedown wait(-1) mouseup")]
    public void InvalidUnitLogsOnceAndReplacesTheEntireScript(string script)
    {
        var errors = new List<string>();
        var parsed = ArlecchinoActionScript.Parse(script, ArlecchinoActionScript.Normal, errors.Add);
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(errors)));
        Assert.Same(ArlecchinoActionScript.Normal, parsed);
    }

    [Fact]
    public void TimedMovementReportsTheOriginalTokenNumberAndDoesNotChangeHeldKeys()
    {
        var errors = new List<string>();
        ArlecchinoActionScript.Parse("s(0.05),attack(0.2),bad", ArlecchinoActionScript.Search, errors.Add);
        Assert.Contains("第 3 个动作", Assert.Single(errors));
        var game = new Combat(normal: "keydown(w),a(0.05),attack(0.2),keyup(w),d(0.03),s(0.04),w(0.01)");
        game.Run();
        Assert.Equal(new[] { MoveForward, MoveLeft, NormalAttack, NormalAttack, MoveRight, MoveBackward, MoveForward },
            game.Pressed);
        Assert.Equal((Start + 450, MoveForward, KeyType.KeyUp), game.Inputs[7]);
        Assert.Equal(Start + 530, game.Now);
    }

    [Fact]
    public void PastedSearchScriptMatchesDefaultAndUsesTxtAttackTiming()
    {
        var game = new Combat(search: ArlecchinoActionScript.DefaultSearch);
        game.State.Opening = true;
        game.OnCheck = () => true;
        game.Run();
        Assert.Equal(new long[] { 150, 600, 850, 1300, 1550, 2000, 2100, 2200, 2300, 2400,
                2850, 3300, 3550, 4000, 4250, 4700, 4950, 5050 },
            game.Inputs.Where(i => i.Action == NormalAttack).Select(i => i.At - Start));
        Assert.Equal(new long[] { 1400, 2000, 2600, 2650, 2750, 3300, 3400, 4000 },
            game.Inputs.Where(i => i.Action == MoveBackward).Select(i => i.At - Start));
        Assert.Equal(Start + 5450, game.Now);
        Assert.Equal(1, game.Checks);
    }

    [Theory]
    [InlineData(2150, NormalAttack)]
    [InlineData(2630, MoveBackward)]
    public void SearchIncreaseInterruptsTimedCommandsAndReleasesInputsImmediately(int at, GIActions key)
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(at, () => game.ChangeBond(25));
        game.Run();
        Assert.Equal((Start + at, key, KeyType.KeyUp), game.Inputs[^2]);
        Assert.Equal((Start + at, ElementalSkill, KeyType.KeyPress), game.Inputs.Last());
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(0, 10, 2)]
    [InlineData(150, 10, 2)]
    [InlineData(0, 100, 2)]
    [InlineData(150, 100, 1)]
    public void OnlyACompleteSeparatedTapAfterChargeCanReplaceThePreCheckTap(int gap, int hold, int taps)
    {
        var pause = gap == 0 ? "" : "wait(0.15),";
        var press = hold == 10 ? "wait(0.01)" : "wait(0.1)";
        var game = new Combat(search: $"mousedown,wait(0.45),mouseup,{pause}mousedown,{press},mouseup");
        game.State.Opening = true;
        game.OnCheck = () => true;
        game.Run();
        Assert.Equal(1 + taps, game.Pressed.Length);
        Assert.Equal(Start + 450 + gap + hold + (taps == 2 ? 650 : 400), game.Now);
    }

    [Fact]
    public void InterruptedTapDuringSearchStillRequiresACompleteTapBeforeCheck()
    {
        var game = new Combat(search: "mousedown,wait(0.45),mouseup,wait(0.15),attack(0.2)");
        game.State.Opening = true;
        game.After(680, () => game.ChangeBond(-7));
        game.OnCheck = () => true;
        game.Run();
        Assert.Equal(new long[] { 0, 450, 600, 680, 830, 930 }, game.Inputs.Select(i => i.At - Start));
        Assert.Equal(Start + 1330, game.Now);
    }

    [Fact]
    public void BlankSearchUsesDefaultWithoutOverwritingCustomNormal()
    {
        var game = new Combat(search: "  \n", normal: "keydown(s),mousedown,wait(0.1),mouseup,keyup(s)");
        game.State.Opening = true;
        game.Run();
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Take(3));
        game.Inputs.Clear();
        game.Run();
        Assert.Equal(new[] { MoveBackward, NormalAttack }, game.Pressed);
    }

    [Fact]
    public async Task DistanceReturnDuringChargeReleasesAllKeysAndResumesFromFreshBond()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 0, Skill = SkillCdState.Ready };
        Task<IDisposable>? movement = null;
        game.After(250, () =>
        {
            movement = game.State.BeginDistanceReturnAsync(CancellationToken.None);
            Assert.False(movement.IsCompleted);
        });
        game.Run(10000);
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed);
        Assert.Equal(new[] { NormalAttack, MoveRight, MoveForward },
            game.Inputs.Where(i => i.Type == KeyType.KeyUp).Select(i => i.Action));
        Assert.Equal(Start + 250, game.Now);
        Assert.Equal(0, game.Checks);
        using (await movement!.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            // 即使回点比一条 attack(10) 更久，也不能在移动时启动下一条指令。
            game.WaitForUpdate(11000);
            game.ChangeBond(25);
            Assert.Null(game.State.TryBeginCommand());
            Assert.True(game.State.Returning);
        }

        game.Inputs.Clear();
        var resumed = game.Now;
        game.After(10, () => game.ChangeBond(-2)); // 回点结束后首帧才确认的旧变化
        game.After(310, () => game.ChangeBond(25)); // 新一轮索敌真正命中
        game.Run();
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.Equal(resumed + 310, game.Inputs.Last().At);
        Assert.Equal(resumed + 310, game.State.WeaponAt);
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DistanceReturnDuringNormalSkipsRemainingNormalsAndWaitsForHud(bool opening)
    {
        var game = new Combat(freshFight: opening);
        Task<IDisposable>? movement = null;
        game.After(350, () => movement = game.State.BeginDistanceReturnAsync(CancellationToken.None));
        game.Run(10000);
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
        Assert.Equal((Start + 350, MoveForward, KeyType.KeyUp), game.Inputs.Last());
        using (await movement!.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            game.Frame = game.Frame with { Bond = null, HudHidden = true };
        }
        game.Inputs.Clear();
        game.Run();
        Assert.Empty(game.Pressed);
        Assert.Equal(0, game.Checks);
        game.Frame = game.Frame with { Bond = 0, HudHidden = false };
        game.Run();
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Take(3));
        Assert.Equal(0, game.State.OpeningNormalsRemaining);
        Assert.Equal(1, game.Checks);
        Assert.Null(game.State.WeaponAt);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
    }

    [Fact]
    public async Task DistanceReturnDuringCheckDoesNotCastFromOldHit()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        Task<IDisposable>? movement = null;
        game.OnCheck = () =>
        {
            game.ChangeBond(25);
            movement = game.State.BeginDistanceReturnAsync(CancellationToken.None);
            Assert.False(movement.IsCompleted);
            return false;
        };
        game.Run(10000);
        Assert.Equal(ProbeInputs, game.Pressed);
        Assert.Equal(1, game.Checks);
        using (await movement!.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            game.Stopped = true;
        }
        game.Run(10000);
        Assert.False(game.State.Returning);
        Assert.Equal(ProbeInputs, game.Pressed);
    }

    [Fact]
    public async Task CancelledReturnDoesNotBlockCommandsOrResetTheOpening()
    {
        var game = new Combat(freshFight: true);
        using var stop = new CancellationTokenSource();
        using (game.State.TryBeginCommand())
        {
            var movement = game.State.BeginDistanceReturnAsync(stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => movement);
            Assert.False(game.State.Returning);
        }
        using (await game.State.BeginDistanceReturnAsync(CancellationToken.None))
            Assert.Null(game.State.TryBeginCommand());
        game.Run();
        Assert.Equal(3, game.Pressed.Take(6).Count(key => key == NormalAttack));
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Skip(6).Take(3));
    }

    [Theory]
    [InlineData(0)] // TXT 首条为 E
    [InlineData(1000)] // 短 attack 段
    [InlineData(10000)]
    public void FirstCommandAttacksDuringStartupThenSearchesOnce(int duration)
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = null, ChangedAt = 0, Skill = SkillCdState.Unknown };
        game.After(950, () => game.Frame = game.Frame with { Bond = 0, ChangedAt = game.Now, Skill = SkillCdState.Ready });
        game.After(1740, () => game.ChangeBond(25));
        game.After(2050, () => game.Stopped = true);
        game.Run(duration);

        Assert.Equal(new[]
        {
            NormalAttack, MoveForward, NormalAttack, MoveForward, NormalAttack, MoveForward,
            MoveForward, MoveRight, NormalAttack, ElementalSkill
        }, game.Pressed);
        Assert.Equal(new long[] { 0, 10, 310, 440, 490, 500, 800, 930, 980, 990, 1290, 1420, 1470 },
            game.Inputs.Take(13).Select(i => i.At - Start));
        Assert.Equal(Start + 1740, game.State.WeaponAt);
        Assert.Equal(0, game.State.OpeningNormalsRemaining);
        Assert.False(game.State.Opening);
    }

    [Fact]
    public void OpeningAttacksDoNotCountAsSearchHitsOrRepeatInNextSegment()
    {
        var game = new Combat(freshFight: true);
        game.After(180, () => game.ChangeBond(-7));
        game.After(1150, () => game.ChangeBond(-6));
        game.Run();

        Assert.Equal(1, game.Checks);
        Assert.Null(game.State.WeaponAt);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Skip(6).Take(3));

        game.Inputs.Clear();
        game.Run();
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
    }

    [Fact]
    public void SecondTenSecondAttackUsesCurrentSkillStateWithoutAnotherOpening()
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = 0 };
        game.Run(10000);
        Assert.Equal(1, game.Checks);
        Assert.False(game.State.Opening);
        game.Inputs.Clear();

        // 期间 E 冷却结束。下一轮 TXT 进行重击和两轮普攻，契量未变再检查。
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.OnCheck = () => true;
        var secondStart = game.Now;
        game.Run(10000);
        Assert.Equal(secondStart, game.Inputs[0].At);
        Assert.Equal(ProbeInputs, game.Pressed);
        Assert.Equal(2, game.Checks);
    }

    [Fact]
    public void MissingBaselineAfterThreeNormalsDefersSearchUntilStableWithoutRepeatingNormals()
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = null, ChangedAt = 0 };
        game.Run();
        Assert.Equal(new[] { NormalAttack, MoveForward, NormalAttack, MoveForward, NormalAttack, MoveForward },
            game.Pressed);
        Assert.True(game.State.Opening);
        Assert.Equal(0, game.State.OpeningNormalsRemaining);
        game.Inputs.Clear();
        game.Frame = game.Frame with { Bond = 0, ChangedAt = game.Now };
        game.Run();
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Take(3));
    }

    [Fact]
    public void OpeningSkillUsesFirstStableReadingArrivingJustAfterThirdNormal()
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = null, ChangedAt = 0 };
        game.After(1490, () => game.Frame = game.Frame with { Bond = 0, ChangedAt = game.Now });
        game.After(1620, () => game.ChangeBond(25));
        game.Run(0);
        Assert.Equal((Start + 1490, MoveForward, KeyType.KeyDown), game.Inputs[12]);
        Assert.Equal(Start + 1620, game.State.WeaponAt);
        Assert.Equal(ElementalSkill, game.Pressed.Last());
    }

    [Fact]
    public void OpeningStopsAndReleasesForwardOnCancellation()
    {
        var game = new Combat(freshFight: true);
        game.After(370, () => game.Stopped = true);
        game.Run(10000);
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
        Assert.Equal((Start + 370, MoveForward, KeyType.KeyUp), game.Inputs.Last());
    }

    [Fact]
    public void OpeningRedBloodRescueInterruptsForwardBeforeSearch()
    {
        var game = new Combat(freshFight: true);
        game.After(360, () => game.Frame = game.Frame with { Red = true, QReady = true });
        game.After(420, () => game.Stopped = true);
        game.Run(10000);
        Assert.Equal(new[] { NormalAttack, MoveForward, ElementalBurst }, game.Pressed);
        Assert.Equal((Start + 360, MoveForward, KeyType.KeyUp), game.Inputs[^2]);
    }

    [Theory]
    [InlineData(1060, 28, 310)]
    [InlineData(1060, 10, 335)]
    [InlineData(1112, 38, 310)] // 第一次武器增契整段都在旧框外
    public void CapturedBondBandInterruptsDirectionalChargeAtConfirmation(int right, int width, int expectedMs)
    {
        var game = new Combat();
        game.State.Opening = true;
        var tracker = new ArlecchinoBondTracker();
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        void Sample(long id)
        {
            tracker.Observe(ArlecchinoBondDetector.MeasurePercent(image), game.Now, id);
            game.Frame = game.Frame with
            {
                Bond = tracker.Stable, Increases = tracker.Increases, Decreases = tracker.Decreases,
                ChangedAt = tracker.LastChangedAt, IncreasedAt = tracker.LastIncreaseAt
            };
        }

        Sample(1);
        game.After(20, () => Sample(2));
        game.After(170, () => Sample(3)); // 方向键先按 150ms，等待期间继续采样，保持零契基线
        game.After(310, () =>
        {
            Cv2.Rectangle(image, new Rect(right - width, 1005, width, 4), new Scalar(140, 144, 255), -1);
            Sample(4);
        });
        game.After(320, () => Sample(4)); // 同一缓存帧不能充当第二次确认
        game.After(335, () => Sample(5));
        game.Run();
        Assert.Equal(Start + expectedMs, game.State.WeaponAt);
        Assert.Equal(0, game.Checks);
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + expectedMs, i.At));
    }

    [Theory]
    [InlineData(25)]
    [InlineData(0)]
    public void ZeroBondSearchKeepsItsOwnBaselineAcrossBriefCaptureLoss(int recovered)
    {
        var game = new Combat();
        game.State.Opening = true;
        var tracker = new ArlecchinoBondTracker();
        void Sample(double? bond)
        {
            tracker.Observe(bond, game.Now, null);
            game.Frame = game.Frame with
            {
                Bond = tracker.Stable, Increases = tracker.Increases, Decreases = tracker.Decreases,
                ChangedAt = tracker.LastChangedAt, IncreasedAt = tracker.LastIncreaseAt
            };
        }
        Sample(0);
        game.After(20, () => Sample(0));
        game.After(260, () => Sample(null)); // 遮挡时必须立刻松开所有按键
        game.After(310, () => Sample(recovered));
        game.After(330, () => Sample(recovered));
        game.Run();
        Assert.Equal(0, tracker.Increases); // 全局重新建基线，不能制造一个跨画面的增契事件
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + 260, i.At));
        Assert.Equal(0, game.Checks);
        Assert.Equal(recovered > 0, game.Pressed.Contains(ElementalSkill));
        Assert.Equal(recovered > 0 ? Start + 330 : (long?)null, game.State.WeaponAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpeningIncreaseReleasesKeysImmediatelyAndAttemptsEvenACoolingSkill(bool ready)
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 0, Skill = ready ? SkillCdState.Ready : SkillCdState.Cooldown };
        game.After(287, () => game.ChangeBond(25));
        game.Run();

        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }, game.Pressed);
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + 287, i.At));
        Assert.Equal(0, game.Checks);
        Assert.Equal(Start + 287, game.State.WeaponAt);
        if (ready) Assert.Equal(game.Inputs.Last().At, game.State.PendingSkillAt);
        else Assert.Null(game.State.PendingSkillAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullBondDecreaseOnlyCountsAsHitWhenCheckAllowsContinuing(bool finished)
    {
        var game = new Combat { OnCheck = () => finished };
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 200 };
        game.After(920, () => game.ChangeBond(-15));
        game.Run();
        Assert.Equal(1, game.Checks);
        Assert.Equal(!finished, game.Pressed.Contains(ElementalSkill));
        if (finished) Assert.Null(game.State.WeaponAt);
        else Assert.Equal(Start + 920, game.State.WeaponAt);
    }

    [Fact]
    public void WholeSearchRunsConsecutivelyThenChecksAndReturnsToNormalWithoutCasting()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.Run();
        Assert.Equal(new[]
        {
            MoveForward, MoveRight, NormalAttack, MoveLeft, MoveForward, NormalAttack,
            MoveLeft, MoveBackward, NormalAttack, NormalAttack, NormalAttack, MoveBackward,
            MoveBackward, NormalAttack, MoveBackward, MoveRight, NormalAttack, MoveForward, NormalAttack,
            NormalAttack, // 最后一击是重击，check 前补普攻
            NormalAttack, MoveForward
        }, game.Pressed);
        Assert.Equal(1, game.Checks);
        Assert.Null(game.State.WeaponAt);
        var start = Start + 4800 + 650;
        Assert.Equal(new long[] { 0, 10, 310, 440 }, game.Inputs.TakeLast(4).Select(i => i.At - start));
        Assert.Equal(490, game.Now - start);
        game.Inputs.Clear();
        game.OnCheck = () => true;
        game.Run();
        Assert.Equal(ProbeInputs, game.Pressed);
        Assert.Equal(2, game.Checks);
    }

    [Fact]
    public void LostHudReleasesKeysAndDoesNotCountAsAnEmptyBondHit()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(270, () => game.Frame = game.Frame with { Bond = null });
        game.Run();
        Assert.All(game.Inputs.Where(i => i.Type == KeyType.KeyUp), i => Assert.Equal(Start + 270, i.At));
        Assert.Equal(0, game.Checks);
        Assert.Null(game.State.WeaponAt);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
    }

    [Fact]
    public void IncreaseThenDecreaseDuringProbePreservesWeaponTime()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.After(650, () => game.ChangeBond(25));
        game.After(1150, () => game.ChangeBond(-25));
        game.Run();
        Assert.Equal(0, game.Checks);
        Assert.Equal(ProbeInputs.Append(ElementalSkill), game.Pressed);
        Assert.Equal(Start + 650, game.State.WeaponAt);
        Assert.NotNull(game.State.PendingSkillAt);
    }

    [Fact]
    public void UnconfirmedRedBurstDoesNotLoopOrStartPostBurstActions()
    {
        var game = new Combat { ConfirmBurst = false };
        game.Frame = game.Frame with { Red = true, QReady = true };
        game.Run();
        Assert.Equal(new[] { ElementalBurst }, game.Pressed);
        Assert.True(game.State.NextBurst > game.Now);
    }

    [Fact]
    public void CancellationWhileHoldingTwoDirectionsAndAttackReleasesAllKeys()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.After(250, () => throw new OperationCanceledException());
        Assert.Throws<OperationCanceledException>(() => game.Run());
        Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed);
        Assert.Equal(0, game.Checks);
    }

    [Fact]
    public void StopDuringNormalMovementReleasesForwardAndDoesNotContinue()
    {
        var game = new Combat();
        game.After(370, () => game.Stopped = true);
        game.Run(duration: 10000);
        Assert.Equal((Start + 370, MoveForward, KeyType.KeyUp), game.Inputs.Last());
    }

    [Theory]
    [InlineData(1499, 100, 0)]
    [InlineData(1500, 100, 1)]
    [InlineData(1500, 30, 0)]
    public void LostTargetGateRequiresHighBondAndFullStall(int elapsed, double bond, int checks)
    {
        var game = new Combat { OnCheck = () => true };
        game.State.NormalSince = Start - elapsed;
        game.Frame = game.Frame with { Bond = bond, ChangedAt = Start - elapsed };
        game.Run();
        Assert.Equal(checks, game.Checks);
        if (checks > 0) Assert.Empty(game.Inputs);
    }

    [Theory]
    [InlineData(-7, 10)]
    [InlineData(25, 199)]
    [InlineData(25, 399)]
    [InlineData(-7, 400)]
    public void NewBondChangeCancelsStallBeforeOpeningParty(double delta, int delay)
    {
        var game = new Combat();
        game.State.NormalSince = Start - 1500;
        game.Frame = game.Frame with { ChangedAt = Start - 1500 };
        if (delay == 400) game.BeforeOpen = () => game.ChangeBond(delta);
        else game.After(delay, () => game.ChangeBond(delta));
        game.Run();
        Assert.Equal(Start + delay, game.Now);
        Assert.Equal(0, game.Checks);
        Assert.Empty(game.Inputs);
        game.Run();
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
    }

    [Fact]
    public void PendingChangeAtPartyKeyDefersStallDecisionUntilConfirmed()
    {
        var game = new Combat();
        game.State.NormalSince = Start - 1500;
        game.Frame = game.Frame with { ChangedAt = Start - 1500 };
        game.BeforeOpen = () => game.PendingFrame = true;
        game.Run();
        Assert.Equal(0, game.Checks);
        Assert.Empty(game.Inputs);
        game.PendingFrame = false;
        game.ChangeBond(-3);
        game.Run();
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
    }

    [Fact]
    public void BondChangeDuringStallCheckCancelsFollowUpSearch()
    {
        var game = new Combat();
        game.State.NormalSince = Start - 1500;
        game.Frame = game.Frame with { ChangedAt = Start - 1500 };
        game.OnCheck = () =>
        {
            Assert.Contains("1.5", game.CheckReason);
            game.ChangeBond(-7);
            return false;
        };
        game.Run();
        Assert.Equal(1, game.Checks);
        Assert.Empty(game.Inputs);
    }

    [Fact]
    public void DecreasingBondDuringTenSecondAttackNeverTriggersAnInternalCheck()
    {
        var game = new Combat();
        game.State.PendingSkillAt = Start;
        game.Frame = game.Frame with { Bond = 200, Skill = SkillCdState.Cooldown, Cooldown = 20 };
        for (int i = 0; i < 21; i++)
            game.After(i * 490 + 200, () => game.ChangeBond(-game.Frame.Bond!.Value * 0.075));
        game.Run(10000, collect: 30);
        Assert.Equal(0, game.Checks);
        Assert.Equal(21, game.Pressed.Count(key => key == MoveForward));
        Assert.Equal(21, game.Pressed.Count(key => key == NormalAttack));
        Assert.Equal(Start + 21 * 490, game.Now);
        // TXT 尾检查仍然可以执行，上一击是普攻时不补按鼠标。
        Assert.True(game.NeedsEndCheck);
        var before = game.Now;
        Assert.False(game.CheckFinished());
        Assert.Equal(before + 400, game.Now);
        Assert.Equal(1, game.Checks);
        Assert.Equal(42, game.Pressed.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(125)]
    [InlineData(400)]
    [InlineData(850)]
    public void ReadySkillMissCompletesBothDefaultNormalsBeforeCheckWithoutAnExtraTap(int preCheckDelayMs)
    {
        var game = new Combat { PreCheckDelayMs = preCheckDelayMs };
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.OnCheck = () =>
        {
            Assert.Equal("E 就绪，重击和两次普攻后契量未变", game.CheckReason);
            Assert.False(game.State.NeedsAttackBeforeCheck);
            Assert.Equal(Start + 450 + 100 + 2 * 490 + preCheckDelayMs, game.Now);
            return true;
        };
        game.Run(10000);
        Assert.Equal(ProbeInputs, game.Pressed);
        Assert.Equal(new long[] { 0, 450, 550, 560, 860, 990, 1040, 1050, 1350, 1480 },
            game.Inputs.Select(i => i.At - Start));
        Assert.Equal(1, game.Checks);
    }

    [Theory]
    [InlineData(500, 450, 1)] // 重击松开，尚未开始普攻
    [InlineData(555, 555, 2)] // 第一次普攻按下期间
    [InlineData(1020, 990, 3)] // 两个单元之间
    [InlineData(1045, 1045, 4)] // 第二次普攻按下期间
    public void StoppingReadySkillComboReleasesMouseAndSkipsCheck(int stop, int lastRelease, int downs)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.After(stop, () => game.Stopped = true);
        game.Run();
        Assert.Equal(Start + stop, game.Now);
        var lastKey = downs == 3 ? MoveForward : NormalAttack;
        Assert.Equal((Start + lastRelease, lastKey, KeyType.KeyUp), game.Inputs.Last());
        Assert.Equal(downs, game.Pressed.Length);
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(125)]
    [InlineData(400)]
    [InlineData(850)]
    public void ScriptCheckAfterSkillTapsOnceAndMergesRepeatedRequests(int preCheckDelayMs)
    {
        var game = new Combat { PreCheckDelayMs = preCheckDelayMs };
        game.State.Opening = true;
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.After(180, () => game.ChangeBond(25));
        game.Run();
        Assert.Equal(ElementalSkill, game.Pressed.Last());
        game.Inputs.Clear();
        var before = game.Now;
        game.CheckFinished();
        Assert.Equal(before + 250 + preCheckDelayMs, game.Now);
        Assert.Equal((before + 150, NormalAttack, KeyType.KeyDown), game.Inputs[0]);
        Assert.Equal((before + 250, NormalAttack, KeyType.KeyUp), game.Inputs[1]);
        game.CheckFinished();
        Assert.Equal(before + 250 + preCheckDelayMs, game.Now);
        Assert.Equal(1, game.Checks);
        game.WaitForUpdate(1500);
        game.CheckFinished();
        Assert.Equal(before + 1750 + 2 * preCheckDelayMs, game.Now);
        Assert.Equal(2, game.Inputs.Count);
        Assert.Equal(2, game.Checks);
    }

    [Fact]
    public void NoEnemySearchNearTenSecondBoundaryDoesNotTriggerAnotherTxtCheck()
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = 0, Skill = SkillCdState.Ready };
        var reasons = new List<string?>();
        game.OnCheck = () =>
        {
            reasons.Add(game.CheckReason);
            game.WaitForUpdate(400);
            return false;
        };
        game.Run(10000);
        Assert.True(game.Now >= Start + 10000);
        Assert.Equal(new[] { "整轮索敌未命中", "E 就绪，重击和两次普攻后契量未变", "整轮索敌未命中" }, reasons);
        Assert.False(game.NeedsEndCheck);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
    }

    [Fact]
    public void EarlierSearchCheckCoversSameAttackButNotNextTenSecondSegment()
    {
        var game = new Combat(freshFight: true);
        game.Frame = game.Frame with { Bond = 0, QReady = false };
        game.Run(10000);
        Assert.Equal(1, game.Checks);
        Assert.True(game.Now >= game.State.NextCheckAt);
        Assert.False(game.NeedsEndCheck);
        game.Run(10000);
        Assert.True(game.NeedsEndCheck);
        Assert.False(game.CheckFinished());
        Assert.Equal(2, game.Checks);
    }

    [Fact]
    public void SkippedOrInterruptedAttacksCannotReusePreviousCompletedSegment()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = 0, QReady = false };
        game.Run(10000);
        Assert.True(game.NeedsEndCheck);
        for (var i = 0; i < 10; i++)
        {
            game.SkipTxtAction(); // 出战确认失败，未进入 Run
            Assert.False(game.NeedsEndCheck);
            game.WaitForUpdate(30);
        }
        game.After(350, () => game.Stopped = true);
        game.Run(10000);
        Assert.False(game.NeedsEndCheck);
        Assert.Equal(0, game.Checks);
        Assert.Equal(KeyType.KeyUp, game.Inputs.Last().Type);
    }

    [Fact]
    public void MissingHudForWholeAttackDoesNotCountAsAnAction()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = null, HudHidden = true };
        game.Run(10000);
        Assert.Empty(game.Inputs);
        Assert.False(game.NeedsEndCheck);
    }

    [Fact]
    public void HudDisappearingBeforeDeadlineSuppressesEndCheckDespitePreviousAttack()
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = 0 };
        game.After(850, () => game.Frame = game.Frame with { Bond = null, HudHidden = true });
        game.Run(10000);
        Assert.Contains(NormalAttack, game.Pressed);
        Assert.False(game.NeedsEndCheck);
    }

    [Fact]
    public void CheckCannotReenterAndIntervalStartsAtCompletionEvenAcrossTxtSegments()
    {
        var game = new Combat { PreCheckDelayMs = 0 };
        game.Frame = game.Frame with { Bond = 0 };
        game.Run();
        game.OnCheck = () =>
        {
            Assert.Equal(1, game.Checks);
            game.WaitForUpdate(2000);
            game.CheckFinished();
            return false;
        };
        game.CheckFinished();
        game.OnCheck = null;
        game.Run(); // 下一条 TXT 指令与上一条共用本场战斗的防重时间
        game.WaitForUpdate(1009);
        game.CheckFinished();
        Assert.Equal(1, game.Checks);
        game.WaitForUpdate(1);
        game.CheckFinished();
        Assert.Equal(2, game.Checks);
    }

    [Fact]
    public void CancelledCheckBeforePartyKeyDoesNotBlockNextCheck()
    {
        var game = new Combat { PreCheckDelayMs = 0 };
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.BeforeOpen = () => game.ChangeBond(-7);
        game.Run();
        Assert.Equal(0, game.Checks);
        game.BeforeOpen = null;
        game.CheckFinished();
        Assert.Equal(1, game.Checks);
    }

    [Fact]
    public void StoppingDuringExtraTapReleasesMouseWithoutChecking()
    {
        var game = new Combat(search: "mousedown,wait(0.45),mouseup");
        game.State.Opening = true;
        game.After(650, () => game.Stopped = true);
        game.Run();
        Assert.Equal((Start + 600, NormalAttack, KeyType.KeyDown), game.Inputs[^2]);
        Assert.Equal((Start + 650, NormalAttack, KeyType.KeyUp), game.Inputs.Last());
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(0, 175, 450)]
    [InlineData(100, 450, 450)]
    [InlineData(100, 520, 550)]
    public void ChargeIncreaseCastsImmediatelyWithoutNormalsOrCheck(double bond, int hit, int cast)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready, Bond = bond, Increases = 7, Decreases = 5 };
        game.After(hit, () => game.ChangeBond(25));
        game.Run();
        Assert.Equal(new[] { NormalAttack, ElementalSkill }, game.Pressed);
        Assert.Equal((Start + 450, NormalAttack, KeyType.KeyUp), game.Inputs[1]);
        Assert.Equal(Start + hit, game.State.WeaponAt);
        Assert.Equal(Start + cast, game.State.PendingSkillAt);
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(300)] // 重击阶段只有减契，仍打完两轮普攻
    [InlineData(580)] // 第一轮减契
    [InlineData(785)] // 第二轮减契
    public void ReadySkillDecreaseUsesTwoCompleteConfiguredNormalsAndSkipsCheck(int hit)
    {
        var game = new Combat(normal: "keydown(a),mousedown,wait(0.08),mouseup,wait(0.1),keyup(a)");
        game.Frame = game.Frame with { Skill = SkillCdState.Ready, Increases = 3, Decreases = 9 };
        game.State.WeaponAt = Start - 2000;
        game.After(hit, () => game.ChangeBond(-7));
        game.Run();
        Assert.Equal(new[] { NormalAttack, MoveLeft, NormalAttack, MoveLeft, NormalAttack, ElementalSkill },
            game.Pressed);
        Assert.Equal(Start + 550 + 2 * 180, game.State.PendingSkillAt);
        Assert.Equal(Start - 2000, game.State.WeaponAt);
        Assert.Equal(0, game.Checks);
    }

    [Theory]
    [InlineData(-7)]
    [InlineData(25)]
    public void LateHitWhilePreparingProbeCheckCastsWithoutOpeningParty(int delta)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.After(1700, () => game.ChangeBond(delta));
        game.Run();
        Assert.Equal(0, game.Checks);
        Assert.Equal(ProbeInputs.Append(ElementalSkill), game.Pressed);
        Assert.Equal(Start + 1700, game.State.PendingSkillAt);
        Assert.Equal(delta > 0 ? Start + 1700 : (long?)null, game.State.WeaponAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    public void ConfirmedDecreaseAtPartyKeyCancelsProbeCheck(int preCheckDelayMs)
    {
        var game = new Combat { PreCheckDelayMs = preCheckDelayMs };
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.BeforeOpen = () => game.ChangeBond(-7);
        game.Run();
        Assert.Equal(0, game.Checks);
        Assert.Equal(Start + 1530 + preCheckDelayMs, game.State.PendingSkillAt);
        Assert.Equal(ProbeInputs.Append(ElementalSkill), game.Pressed);
        Assert.Null(game.State.WeaponAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OncePartyIsOpenProbeUsesCheckResultAndSearchHasAFreshBaseline(bool finished)
    {
        var game = new Combat(search: "keydown(a),mousedown,wait(0.45),mouseup,keyup(a)");
        game.Frame = game.Frame with { Skill = SkillCdState.Ready };
        game.OnCheck = () =>
        {
            Assert.Equal(1, game.Checks);
            game.ChangeBond(25);
            game.After(180, () => game.ChangeBond(25));
            return finished;
        };
        game.Run();
        Assert.Equal(1, game.Checks);
        if (finished)
        {
            Assert.Equal(ProbeInputs, game.Pressed);
            Assert.Null(game.State.WeaponAt);
        }
        else
        {
            Assert.Equal(ProbeInputs.Concat(new[] { MoveLeft, NormalAttack, ElementalSkill }), game.Pressed);
            Assert.Equal(Start + 1930 + 180, game.State.WeaponAt);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(29, false)]
    [InlineData(30, false)]
    [InlineData(31, false)]
    [InlineData(200, false)]
    public void UnchangedProbeExitsOrSearchesAtAnyBond(double bond, bool finished)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Skill = SkillCdState.Ready, Bond = bond };
        game.OnCheck = () => finished;
        game.Run();
        Assert.Equal(ProbeInputs, game.Pressed.Take(ProbeInputs.Length));
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
        if (finished)
        {
            Assert.Equal(1, game.Checks);
            Assert.Equal(ProbeInputs, game.Pressed);
        }
        else
        {
            Assert.Equal(new[] { MoveForward, MoveRight, NormalAttack }, game.Pressed.Skip(ProbeInputs.Length).Take(3));
            Assert.Equal(2, game.Checks); // 第二次来自整轮索敌落空
        }
        Assert.Null(game.State.WeaponAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HiddenHudAfterProbeResumesSearchBeforeAnotherProbeEvenAcrossTxtSegments(bool nextSegment)
    {
        var game = new Combat(search: "keydown(a),mousedown,wait(0.45),mouseup,keyup(a)");
        game.Frame = game.Frame with { Skill = SkillCdState.Ready, Bond = 0 };
        game.OnCheck = () =>
        {
            Assert.Equal(1, game.Checks);
            game.Frame = game.Frame with { HudHidden = true, Bond = null };
            game.After(540, () => game.Frame = game.Frame with { HudHidden = false, Bond = 0, ChangedAt = game.Now });
            game.After(670, () => game.ChangeBond(25));
            return false;
        };
        game.Run(nextSegment ? 1000 : 2600);
        if (nextSegment)
        {
            Assert.Equal(ProbeInputs, game.Pressed);
            game.Run(670);
        }
        Assert.Equal(ProbeInputs.Concat(new[] { MoveLeft, NormalAttack, ElementalSkill }), game.Pressed);
        Assert.Equal(1, game.Checks);
        Assert.Equal(game.Inputs.Last().At, game.State.WeaponAt);
    }

    [Fact]
    public void ZeroBondOpeningAndProbeMissCastOnlyAfterReacquiringEnemy()
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Bond = 0, Skill = SkillCdState.Ready };
        game.Run(); // 开场整轮索敌落空
        Assert.Equal(1, game.Checks);
        Assert.DoesNotContain(ElementalSkill, game.Pressed);
        Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed.TakeLast(2));

        game.Inputs.Clear();
        game.OnCheck = () =>
        {
            // 重击和两次普攻未命中，重新索敌时才触发武器特效。
            game.After(270, () => game.ChangeBond(25));
            return false;
        };
        game.Run();

        Assert.Equal(2, game.Checks);
        Assert.Equal(ProbeInputs.Concat(new[] { MoveForward, MoveRight, NormalAttack, ElementalSkill }), game.Pressed);
        Assert.Equal(game.State.WeaponAt, game.State.PendingSkillAt);
        Assert.Equal(game.Inputs.Last().At, game.State.WeaponAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ImmediateCollectionRetriesOnlyAfterTwoNormalUnitsAndAlwaysCloses(bool firstHit)
    {
        var game = new Combat();
        game.State.PendingSkillAt = Start;
        game.Frame = game.Frame with { Bond = 20, QReady = true };
        if (firstHit) game.After(250, () => game.ChangeBond(25));
        game.Run();
        var expected = firstHit ? new[] { NormalAttack } : new[]
        {
            NormalAttack, NormalAttack, MoveForward, NormalAttack, MoveForward, NormalAttack
        };
        Assert.Equal(expected, game.Pressed);
        Assert.Null(game.State.PendingSkillAt);
        Assert.Equal(firstHit, game.State.WeaponAt.HasValue);
    }

    [Fact]
    public void CollectionThresholdUsesConfiguredPercentAcrossAttackSegments()
    {
        var game = new Combat();
        game.State.PendingSkillAt = Start;
        game.Frame = game.Frame with { Bond = 70 };
        game.Run(collect: 70);
        Assert.Equal(Start, game.State.PendingSkillAt);
        game.After(200, () => game.ChangeBond(25));
        game.Run(collect: 75);
        Assert.Null(game.State.PendingSkillAt);
        Assert.Equal(new[] { NormalAttack, MoveForward, NormalAttack }, game.Pressed);
    }

    [Theory]
    [InlineData(5.0, 5, true, false)]
    [InlineData(5.1, 5, true, true)]
    [InlineData(7.0, 8, true, false)]
    [InlineData(9.0, 8, false, false)]
    public void LowBondRequiresReadyQAndStrictlyGreaterCustomCooldown(
        double cooldown, int threshold, bool ready, bool expectBurst)
    {
        var game = new Combat { ConfirmBurst = false };
        game.Frame = game.Frame with { Bond = 30, QReady = ready, Cooldown = cooldown };
        game.Run(threshold: threshold);
        if (expectBurst) Assert.Equal(new[] { ElementalBurst }, game.Pressed);
        else Assert.Equal(new[] { NormalAttack, MoveForward }, game.Pressed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RedInterruptsSearchAndUsesReadySkillBeforeQThenChargesAndRecasts(bool ready)
    {
        var game = new Combat();
        game.State.Opening = true;
        game.Frame = game.Frame with { Skill = ready ? SkillCdState.Ready : SkillCdState.Cooldown };
        game.After(250, () => game.Frame = game.Frame with { Red = true, QReady = true });
        game.After(ready ? 3050 : 2450, () => game.ChangeBond(25));
        game.Run();
        var expected = new List<GIActions> { MoveForward, MoveRight, NormalAttack };
        if (ready) expected.Add(ElementalSkill);
        expected.AddRange(new[] { ElementalBurst, NormalAttack, ElementalSkill, NormalAttack });
        Assert.Equal(expected, game.Pressed);
        Assert.NotNull(game.State.WeaponAt);
        Assert.Null(game.State.PendingSkillAt);
    }

    [Theory]
    [InlineData(1000, false)]
    [InlineData(15000, true)]
    [InlineData(null, true)]
    public void LowBondBurstWithoutIncreaseUsesWeaponTimeToChooseCheckOrSearch(int? age, bool search)
    {
        var game = new Combat();
        game.Frame = game.Frame with { Bond = 20, QReady = true };
        game.State.WeaponAt = Start - age;
        game.Run();
        Assert.Equal(new[] { ElementalBurst, NormalAttack }, game.Pressed.Take(2));
        if (search) Assert.Equal(MoveForward, game.Pressed[2]);
        else Assert.Equal(new[] { NormalAttack, ElementalSkill }, game.Pressed.Skip(2));
        Assert.Equal(1, game.Checks);
        Assert.Equal(!search, game.State.PendingSkillAt.HasValue);
    }
}
