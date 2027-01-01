using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using Xunit;

namespace ServantTargeted;

public sealed class ServantSkillChargeTests
{
    private const string Combo = "keypress(E),wait(0.12),keypress(e),wait(0.17),\nmousedown,wait(0.4),mouseup,wait(0.15)";
    private const string Short = "keypress(E),mousedown,wait(0.5),mouseup";
    private readonly AutoFightConfig _config = new()
    {
        ServantOpening = "w(0.1)", ServantNormal = "a(0.2)", ServantChargeDelay = 5, ServantSkillCharge = Combo
    };
    private readonly List<(Button, Stroke)> _sent = [];
    private readonly List<string> _log = [];
    private ServantCombat _combat = null!;

    private Checkpoint Tick(long time, double? bond = 35, int increases = 1,
        SkillCdState skill = SkillCdState.Unknown, long? weapon = null) =>
        _combat.Tick(time, new ServantFrame(time, bond, increases, 0, false, skill, BurstReadyState.Unknown,
            WeaponGainAt: weapon));

    private void Open(double bond = 35)
    {
        _combat = new(_config.CreateServantOptions(Assert.Fail), (key, stroke) => _sent.Add((key, stroke)), _log.Add);
        Tick(0, bond, 0, SkillCdState.Ready);
        Assert.Equal(Checkpoint.OpeningHit, Tick(10, bond, 1, SkillCdState.Ready));
        Assert.Equal((Button.W, Stroke.Up), _sent.Last());
        _sent.Clear();
    }

    [Fact]
    public void CheckResumesIntoOneSequenceWithoutExtraSkillDelayOrNormalAttack()
    {
        Open();
        Tick(410, null);
        Tick(529);
        Assert.Equal((Button.Skill, Stroke.Press), Assert.Single(_sent));
        Tick(530);
        Tick(699);
        Assert.Equal(2, _sent.Count);
        Assert.All(_sent, press => Assert.Equal((Button.Skill, Stroke.Press), press));
        Tick(700);
        Tick(1099, 200, 2, SkillCdState.Cooldown, 800);
        Assert.Equal((Button.Attack, Stroke.Down), _sent.Last());
        Tick(1100, 200, 2);
        Assert.Equal((Button.Attack, Stroke.Up), _sent.Last());
        Tick(1249, 200, 2);
        Assert.Equal(Phase.Collect, _combat.Current);
        Tick(1250, 200, 2);
        Assert.Equal(Phase.Main, _combat.Current);
        Assert.Equal(4, _sent.Count);
        Assert.Equal(2, _log.Count(line => line.StartsWith("按下 E")));
        Assert.Single(_log, line => line.StartsWith("开始重击"));
        Assert.False(_combat.Pending);
        Assert.False(_combat.WeaponAvailable(1250));
    }

    [Fact]
    public void UpdatingDuringOpeningOnlyChangesNextComboInTheSameFight()
    {
        Open();
        Tick(410);
        _config.ServantSkillCharge = "d(0.1)," + Short;
        _config.ServantProbeSkillCharge = Short;
        Tick(530);
        Tick(700);
        Tick(1100, 180, 2);
        Tick(1250, 180, 2);
        Assert.Equal(2, _sent.Count(p => p.Item1 == Button.Skill));
        Assert.Equal(Phase.Main, _combat.Current);
        _sent.Clear();
        Tick(2000, 10, 2, SkillCdState.Ready);
        Assert.Equal(Phase.Probe, _combat.Current);
        Tick(2010, 35, 3, weapon: 2010);
        Assert.Equal(Phase.Collect, _combat.Current);
        Assert.Equal(new[] { (Button.Skill, Stroke.Press), (Button.Attack, Stroke.Down) }, _sent);
        Tick(2510, 180, 4);
        Assert.Equal((Button.Attack, Stroke.Up), _sent.Last());
        Assert.Equal(Phase.Main, _combat.Current);
    }

    [Fact]
    public void MissingBondDuringTheHoldDoesNotReleaseEarlyOrPreventFullCollection()
    {
        _config.ServantSkillCharge = Short;
        Open();
        Tick(410);
        Assert.Equal(Checkpoint.None, Tick(520, null, skill: SkillCdState.Cooldown));
        Assert.True(_combat.Pending);
        Assert.Equal(Checkpoint.None, Tick(880, null));
        Assert.DoesNotContain((Button.Attack, Stroke.Up), _sent);
        Tick(910, 200, 2, weapon: 900);
        Assert.Equal((Button.Attack, Stroke.Up), _sent.Last());
        Assert.Equal(Phase.Main, _combat.Current);
        Assert.False(_combat.Pending);
    }

    [Fact]
    public void CrossingTheThresholdAfterStandaloneSkillNeverReplaysTheCombo()
    {
        _config.ServantChargeDelay = 0.35;
        _config.ServantSkillCharge = Short;
        Open(80);
        Tick(410, 80);
        Tick(510, 80);
        Tick(610, 80);
        Tick(640, 59, skill: SkillCdState.Cooldown);
        Tick(759, 59);
        Assert.Equal(3, _sent.Count);
        Tick(760, 59);
        Assert.Equal(4, _sent.Count);
        Assert.Equal((Button.Attack, Stroke.Down), _sent.Last());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturningDuringComboClearsQueuedKeysAndReleasesTheMouse(bool holding)
    {
        Open();
        Tick(410);
        if (holding)
        {
            Tick(530);
            Tick(700);
        }
        Assert.Equal(Checkpoint.Returned, _combat.Returned());
        if (holding) Assert.Equal((Button.Attack, Stroke.Up), _sent.Last());
        _sent.Clear();
        Tick(1300);
        Tick(1310);
        Assert.DoesNotContain(_sent, key => key.Item1 is Button.Skill or Button.Attack);
    }

    [Fact]
    public void PrefixDoesNotConfirmSkillOrStartCollectionBeforeRealKeyPresses()
    {
        _config.ServantSkillCharge = "wait(0.1),w(0.1),mousedown,wait(0.05),mouseup,wait(0.05)," +
                                      "keypress (e ),wait(0.1),mousedown,wait(0.4),mouseup";
        Open();
        Tick(410);
        Assert.Empty(_sent);
        Tick(510, skill: SkillCdState.Cooldown);
        Tick(610, skill: SkillCdState.Cooldown);
        Tick(660, skill: SkillCdState.Cooldown);
        Assert.Equal(new[] { (Button.W, Stroke.Down), (Button.W, Stroke.Up),
            (Button.Attack, Stroke.Down), (Button.Attack, Stroke.Up) }, _sent);
        Assert.Null(_combat.SkillConfirmedAt);
        Assert.Empty(_log);
        Tick(710);
        Assert.Equal((Button.Skill, Stroke.Press), _sent.Last());
        Tick(750, skill: SkillCdState.Cooldown);
        Assert.Null(_combat.SkillConfirmedAt);
        Tick(810, skill: SkillCdState.Cooldown);
        Assert.Equal(810, _combat.SkillConfirmedAt);
        Assert.Equal((Button.Attack, Stroke.Down), _sent.Last());
        Assert.Single(_log, line => line.StartsWith("开始重击"));
        Tick(1210, 180, 2);
        Assert.Equal(Phase.Main, _combat.Current);
        Assert.False(_combat.Pending);
    }

    [Fact]
    public void DisablingExecutionLogDoesNotChangeKeysAndCanBeReversedDuringCombat()
    {
        Open();
        Assert.True(_combat.LogEnabled);
        _config.ServantLogEnabled = false;
        Tick(410);
        Tick(530);
        Assert.Equal(2, _sent.Count(k => k == (Button.Skill, Stroke.Press)));
        Assert.Empty(_log);
        _config.ServantLogEnabled = true;
        Tick(700);
        Assert.Equal((Button.Attack, Stroke.Down), _sent.Last());
        Assert.StartsWith("开始重击", Assert.Single(_log));
    }

    [Fact]
    public void GainBeforeMouseDownDoesNotCountAndRetryDoesNotReplaySkill()
    {
        Open();
        Tick(410);
        Tick(530, 60, 2, SkillCdState.Cooldown);
        Tick(700, 60, 2);
        Tick(1100, 60, 2);
        Tick(1250, 60, 2);
        Assert.Equal(Phase.RetryNormal, _combat.Current);
        Tick(1260, 60, 2);
        Tick(1460, 60, 2);
        Assert.Equal(Phase.RetryCollect, _combat.Current);
        Tick(1470, 60, 2);
        Assert.Equal(2, _sent.Count(p => p.Item1 == Button.Skill));
        Assert.Equal(2, _sent.Count(p => p == (Button.Attack, Stroke.Down)));
        Assert.True(_combat.Pending);
    }

    [Fact]
    public void WeaponOnlyGainKeepsPendingSkillWithoutRetry()
    {
        _config.ServantSkillCharge = Short;
        Open();
        Tick(410);
        Tick(910, 60, 2, SkillCdState.Cooldown, 600);
        Assert.True(_combat.Pending);
        Assert.False(_combat.WeaponAvailable(910));
        Assert.Equal(Phase.Main, _combat.Current);
    }

    [Fact]
    public void HighBondUsesOrdinaryTripleSkillUnlessOpeningCollectionIsForced()
    {
        _config.ServantSkillCharge = Short;
        Open(60);
        Tick(410, 60);
        Tick(510, 60);
        Tick(610, 60);
        Assert.Equal(Phase.Normal, _combat.Current);
        Assert.Equal(3, _sent.Count);
        Assert.All(_sent, press => Assert.Equal((Button.Skill, Stroke.Press), press));
        _config.ServantCollectOpening = true;
        Open(60);
        Tick(410, 60);
        Assert.Equal((Button.Attack, Stroke.Down), _sent.Last());
    }

    [Fact]
    public void RedHealthReleasesHeldKeysBeforeBurstAndDiscardsTheRestOfTheCombo()
    {
        _config.ServantSkillCharge = "keypress(E),keydown(w),mousedown,wait(0.5),mouseup,keyup(w)";
        Open();
        Tick(410);
        _combat.Tick(500, new ServantFrame(500, 35, 1, 0, true, SkillCdState.Unknown, BurstReadyState.Ready));
        Assert.Contains((Button.W, Stroke.Up), _sent);
        Assert.Contains((Button.Attack, Stroke.Up), _sent);
        Assert.Equal((Button.Burst, Stroke.Press), _sent.Last());
        Assert.Equal(Phase.ConfirmBurst, _combat.Current);
    }

    [Fact]
    public void ResetRevertsToOriginalTimingAndKeepsTheEditorInSync()
    {
        var options = _config.CreateServantOptions(Assert.Fail);
        Assert.NotNull(options.SkillCharge!());
        _config.ServantSkillCharge = "";
        Assert.Null(options.SkillCharge!());
        _config.ServantChargeDelay = 0.6;
        Assert.Equal("keypress(E),wait(0.1),keypress(E),wait(0.1),keypress(E),wait(0.4),\n" +
                     "mousedown,wait(0.45),mouseup,wait(0.15)", _config.SkillChargeEditorText);
        _config.ServantChargeDelay = 0;
        var steps = ServantScript.ParseSkillCharge(_config.SkillChargeEditorText);
        Assert.Equal(200, steps.TakeWhile(s => s.Button != Button.Attack).Sum(s => s.Duration));
        Assert.Throws<FormatException>(() => ServantScript.Parse(Combo));
    }

    [Theory]
    [InlineData("mousedown,wait(0.5),mouseup")]
    [InlineData("wait(0.1),mousedown,keypress(E),wait(0.5),mouseup")]
    [InlineData("attack(0.1),keypress(E),wait(0.5)")]
    [InlineData("keypress(E),wait(0.1),mousedown,mouseup")]
    [InlineData("keypress(E),attack(1)")]
    [InlineData(Short + ",keypress(E)")]
    [InlineData(Short + ",mousedown,wait(0.5),mouseup")]
    [InlineData("keypress(E)")]
    [InlineData("wait(0.1)")]
    public void CustomScriptsRunExactlyAsEntered(string script)
    {
        _config.ServantSkillCharge = script;
        Open();
        for (int t = 410; t <= 1410 && _combat.Current != Phase.Main; t += 10)
            Tick(t, t < 500 ? 35 : 180, t < 500 ? 1 : 2);
        var input = ServantScript.ParseSkillCharge(script).Where(s => s.Stroke != Stroke.Wait);
        Assert.Equal(input.Select(s => (s.Button, s.Stroke)), _sent);
        Assert.Equal(Phase.Main, _combat.Current);
    }

    [Theory]
    [InlineData("keypress(E)", 1)]
    [InlineData("wait(0.1)", 0)]
    [InlineData("mousedown,wait(0.1),mouseup", 0)]
    public void OmittedInputsDoNotCauseAutomaticCollectionOrRetry(string script, int presses)
    {
        _config.ServantSkillCharge = script;
        Open();
        Tick(410);
        Tick(510, skill: SkillCdState.Cooldown);
        Tick(520, skill: SkillCdState.Cooldown);
        Assert.Equal(Phase.Normal, _combat.Current);
        Assert.Equal(presses, _sent.Count(k => k.Item1 == Button.Skill));
        Assert.Equal(script.StartsWith("mousedown") ? 1 : 0, _sent.Count(k => k == (Button.Attack, Stroke.Down)));
        Assert.Equal(presses == 1, _combat.Pending);
    }

    [Theory]
    [InlineData("keypress(Q),mousedown,wait(0.5),mouseup")]
    [InlineData("keypress(E),mousedown,wait(0.5)")]
    [InlineData("keydown(w),keypress(E),wait(0.3)")]
    [InlineData("wait(-1),keypress(E)")]
    [InlineData("keyup(d),keypress(E)")]
    public void InvalidSavedCombosFallBackWithoutChangingOtherScripts(string script)
    {
        Assert.Throws<FormatException>(() => ServantScript.ParseSkillCharge(script));
        _config.ServantSkillCharge = script;
        var options = _config.CreateServantOptions(_log.Add);
        Assert.Single(_log);
        Assert.Null(options.SkillCharge!());
        Assert.Equal(ServantScript.Parse("a(0.2)"), options.Normal);
    }
}
