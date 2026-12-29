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
        Assert.Equal(0.6, original.ServantChargeDelay);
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
