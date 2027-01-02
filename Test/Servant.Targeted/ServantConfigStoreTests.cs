using System.Text.Json;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using Xunit;

namespace ServantTargeted;

public sealed class ServantConfigStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bgi-servant-").FullName;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly ServantConfigStore _store = new(Options, e => Assert.Fail(e.Message));

    [Theory]
    [InlineData(null)]
    [InlineData("锄地")]
    public void MigratesInlineSettingsWithoutChangingAnyOriginalField(string? group)
    {
        var old = JsonSerializer.Deserialize<AutoFightConfig>("""
            {"arlecchinoAutoEnabled":true,"qiKong":45,"skillCdForQ":15,
             "servantEnabled":true,"servantCollectBelow":47,"servantNormal":"attack(1)"}
            """, Options)!;
        _store.Load(_root, old, group);
        string main = JsonSerializer.Serialize(old, _store.MainOptions);
        Assert.DoesNotContain("\"servant", main);
        Assert.Contains("\"arlecchinoAutoEnabled\":true", main);
        string separate = File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories)));
        Assert.DoesNotContain("arlecchinoAutoEnabled", separate);
        Assert.Contains("\"servantEnabled\":true", separate);

        var original = JsonSerializer.Deserialize<AutoFightConfig>(main, Options)!;
        Assert.True(original.ArlecchinoAutoEnabled);
        Assert.Equal(45, original.QiKong);
        Assert.Equal(15, original.SkillCdForQ);
        original.ArlecchinoAutoEnabled = false;
        original.QiKong = 70;
        _store.Load(_root, original, group);
        Assert.False(original.ArlecchinoAutoEnabled);
        Assert.Equal(70, original.QiKong);
        Assert.True(original.ServantEnabled);
        Assert.False(original.ServantReuseDetection);
        Assert.Equal(47, original.ServantCollectBelow);
        Assert.Equal("attack(1)", original.ServantNormal);
        Assert.Equal("attack(1)", original.ServantSecondNormal);
        Assert.Equal(0.6, original.ServantChargeDelay);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("锄地")]
    public void LegacyFourAttacksSplitOnceAndEachUnitRoundTripsIndependently(string? group)
    {
        string first = ServantScript.Normal.Replace("0.13", "0.21");
        string second = ServantScript.SecondNormal.Replace("0.05", "0.08");
        string old = first + ",\r\n" + second;
        _store.Save(_root, JsonSerializer.Serialize(new { servantNormal = old }), group);
        var config = new AutoFightConfig();
        _store.Load(_root, config, group);
        Assert.Equal(first, config.ServantNormal);
        Assert.Equal(second, config.ServantSecondNormal);
        var actions = config.CreateServantOptions(Assert.Fail);
        Assert.Equal(ServantScript.Parse(old), actions.Normal.Concat(actions.SecondNormal));

        // 新设置明确填入了第二套，第一套即使有四段也不能在读档时再次拆开。
        config.ServantNormal = old;
        config.ServantSecondNormal = "d(0.7)";
        _store.Save(_root, _store.Snapshot(config), group);
        var reloaded = new AutoFightConfig();
        _store.Load(_root, reloaded, group);
        Assert.Equal(old, reloaded.ServantNormal);
        Assert.Equal("d(0.7)", reloaded.ServantSecondNormal);
        Assert.DoesNotContain("servant", JsonSerializer.Serialize(reloaded, _store.MainOptions), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyDirectionSpanningBothUnitsKeepsTheKeysPaired()
    {
        const string click = "mousedown,wait(0.01),mouseup";
        string old = $"keydown(w),{click},{click},{click},{click},keyup(w)";
        var restored = JsonSerializer.Deserialize<AutoFightConfig>(JsonSerializer.Serialize(new { servantNormal = old }), Options)!;
        Assert.Equal(old, restored.ServantNormal);
        Assert.Equal(old, restored.ServantSecondNormal);
        var actions = restored.CreateServantOptions(Assert.Fail);
        Assert.Equal(actions.Normal, actions.SecondNormal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidUnitFallsBackWithoutChangingItsPartner(bool firstInvalid)
    {
        var warnings = new List<string>();
        var config = new AutoFightConfig
        {
            ServantNormal = firstInvalid ? "" : "w(0.2),",
            ServantSecondNormal = firstInvalid ? "d(0.5)," : "keydown(d)"
        };
        var options = config.CreateServantOptions(warnings.Add);
        Assert.Equal(ServantScript.Parse(firstInvalid ? ServantScript.Normal : "w(0.2)"), options.Normal);
        Assert.Equal(ServantScript.Parse(firstInvalid ? "d(0.5)" : ServantScript.SecondNormal), options.SecondNormal);
        Assert.Contains(firstInvalid ? "普攻单元一" : "普攻单元二", Assert.Single(warnings));
    }

    [Fact]
    public void GlobalAndGroupFilesAreIndependentAndNeverOverrideOriginalSwitch()
    {
        var current = new AutoFightConfig { ServantEnabled = true, ServantChargeDelay = 0.35, ServantSkipCheckMaxVotes = 2, ServantReuseDetection = true };
        var snapshot = _store.Snapshot(current);
        current.ServantEnabled = false;
        Assert.False(current.CreateServantOptions(Assert.Fail).ReuseDetection);
        current.ServantReuseDetection = false;
        current.ServantChargeDelay = 0;
        current.ServantSkipCheckMaxVotes = 0;
        _store.Save(_root, snapshot);
        _store.Save(_root, _store.Snapshot(current), "组 A");
        var loaded = new AutoFightConfig { ArlecchinoAutoEnabled = true };
        _store.Load(_root, loaded);
        Assert.True(loaded.ServantEnabled);
        Assert.True(loaded.CreateServantOptions(Assert.Fail).ReuseDetection);
        Assert.Equal(350, loaded.CreateServantOptions(Assert.Fail).ChargeDelayMs);
        Assert.Equal(2, loaded.CreateServantOptions(Assert.Fail).SkipCheckMaxVotes);
        _store.Load(_root, loaded, "组 A");
        Assert.False(loaded.ServantEnabled);
        Assert.False(loaded.ServantReuseDetection);
        Assert.True(loaded.ArlecchinoAutoEnabled);
        Assert.Equal(0, loaded.CreateServantOptions(Assert.Fail).ChargeDelayMs);
        Assert.Equal(0, loaded.CreateServantOptions(Assert.Fail).SkipCheckMaxVotes);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void OldSkillChargeIsCopiedOnceAndResettingOnlyOneComboSurvivesReload()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Servant"));
        File.WriteAllText(Path.Combine(_root, "Servant", "global.json"),
            """{"servantSkillCharge":"keypress(E),mousedown,wait(0.4),mouseup"}""");
        var current = new AutoFightConfig();
        _store.Load(_root, current);
        var options = current.CreateServantOptions(Assert.Fail);
        Assert.True(current.ServantLogEnabled);
        Assert.NotNull(options.SkillCharge!());
        Assert.Equal(options.SkillCharge(), options.ProbeSkillCharge!());
        current.ServantSkillCharge = "w(0.1),keypress(E),mousedown,wait(0.5),mouseup";
        Assert.Equal(400, options.ProbeSkillCharge()!.Sum(s => s.Duration));
        current.ServantProbeSkillCharge = "";
        current.ServantLogEnabled = false;
        _store.Save(_root, _store.Snapshot(current));

        var loaded = new AutoFightConfig();
        _store.Load(_root, loaded);
        var restored = loaded.CreateServantOptions(Assert.Fail);
        Assert.Null(restored.ProbeSkillCharge!());
        Assert.Equal(ServantScript.DefaultSkillCharge(600), loaded.ProbeSkillChargeEditorText);
        Assert.Equal(600, restored.SkillCharge!()!.Sum(s => s.Duration));
        Assert.False(loaded.ServantLogEnabled);
        Assert.DoesNotContain("servant", JsonSerializer.Serialize(loaded, _store.MainOptions), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SkillChargeScriptsStayInSeparateServantFilesAndReloadAsActions()
    {
        var config = new AutoFightConfig { ServantSkillCharge = "keypress(E),mousedown,wait(0.4),mouseup" };
        _store.Save(_root, _store.Snapshot(config));
        config.ServantSkillCharge = "keypress(E),wait(0.2),mousedown,wait(0.5),mouseup";
        config.ServantProbeSkillCharge = "wait(0.1),keypress(E),mousedown,wait(0.2),mouseup";
        config.ServantLogEnabled = false;
        _store.Save(_root, _store.Snapshot(config), "组 A");
        Assert.DoesNotContain("skillCharge", JsonSerializer.Serialize(config, _store.MainOptions), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("editorText", _store.Snapshot(config), StringComparison.OrdinalIgnoreCase);
        var loaded = new AutoFightConfig();
        _store.Load(_root, loaded);
        Assert.Equal(400, loaded.CreateServantOptions(Assert.Fail).SkillCharge!()!.Sum(s => s.Duration));
        Assert.True(loaded.ServantLogEnabled);
        Assert.Null(loaded.CreateServantOptions(Assert.Fail).ProbeSkillCharge!());
        _store.Load(_root, loaded, "组 A");
        Assert.False(loaded.ServantLogEnabled);
        Assert.Equal(300, loaded.CreateServantOptions(Assert.Fail).ProbeSkillCharge!()!.Sum(s => s.Duration));
        Assert.Equal(config.ServantSkillCharge, loaded.SkillChargeEditorText);
        Assert.Equal(700, loaded.CreateServantOptions(Assert.Fail).SkillCharge!()!.Sum(s => s.Duration));
    }

    [Fact]
    public void OriginalOnlyConfigNeedsNoNewFileAndInvalidGroupCannotEscape()
    {
        var original = new AutoFightConfig { ArlecchinoAutoEnabled = true };
        _store.Load(_root, original);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        Assert.Throws<ArgumentException>(() => _store.Save(_root, _store.Snapshot(original), "../config"));
    }

    [Fact]
    public void MalformedSideFileKeepsTheOriginalSwitchAndIsBackedUpOnNextSave()
    {
        var config = new AutoFightConfig { ArlecchinoAutoEnabled = true };
        Directory.CreateDirectory(Path.Combine(_root, "Servant"));
        File.WriteAllText(Path.Combine(_root, "Servant", "global.json"), "{broken");
        var warnings = new List<Exception>();
        var store = new ServantConfigStore(Options, warnings.Add);
        store.Load(_root, config);
        Assert.Single(warnings);
        Assert.True(config.ArlecchinoAutoEnabled);
        store.Save(_root, store.Snapshot(config));
        Assert.Equal("{broken", File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "*.bak", SearchOption.AllDirectories))));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
