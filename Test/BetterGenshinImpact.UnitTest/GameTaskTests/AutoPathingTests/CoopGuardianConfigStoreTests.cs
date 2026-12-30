using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public sealed class CoopGuardianConfigStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bgi-coop-guardian-").FullName;
    private const string Group = "四人锄地";
    private string FilePath => Path.Combine(_root, "CoopGuardian", "Groups", Group + ".json");

    [Fact]
    public void OriginalGroupKeepsDefaultOffAndCreatesNoExtraFiles()
    {
        var config = new PathingPartyConfig();
        CoopGuardianConfigStore.Load(_root, Group, config);
        Assert.False(config.GuardianCoopSkillEnabled);
        CoopGuardianConfigStore.Save(_root, Group, false);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void MigratesOldSwitchAndPreservesOriginalAndServantSettings()
    {
        var options = ConfigService.JsonOptions;
        var config = JsonSerializer.Deserialize<PathingPartyConfig>("""
            {"guardianCoopSkillEnabled":true,"guardianAvatarIndex":"3",
             "guardianElementalSkillSecondInterval":"8","guardianElementalSkillLongPress":true,
             "autoFightConfig":{"servantEnabled":true,"arlecchinoAutoEnabled":true}}
            """, options)!;
        CoopGuardianConfigStore.Load(_root, Group, config);
        using var file = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.Single(file.RootElement.EnumerateObject());
        Assert.True(file.RootElement.GetProperty("guardianCoopSkillEnabled").GetBoolean());
        var main = JsonSerializer.Serialize(config, CoopGuardianConfigStore.LocalOptions);
        Assert.DoesNotContain("guardianCoopSkillEnabled", main);
        Assert.DoesNotContain("servantEnabled", main);
        var original = JsonSerializer.Deserialize<PathingPartyConfig>(main, options)!;
        Assert.False(original.GuardianCoopSkillEnabled);
        Assert.Equal("3", original.GuardianAvatarIndex);
        Assert.True(original.GuardianElementalSkillLongPress);
        Assert.True(original.AutoFightConfig.ArlecchinoAutoEnabled);

        // 模拟原版修改并重写配置组，切回后只恢复新增的开关。
        original.GuardianElementalSkillSecondInterval = "12";
        var rewritten = JsonSerializer.Serialize(original, CoopGuardianConfigStore.LocalOptions);
        var loaded = JsonSerializer.Deserialize<PathingPartyConfig>(rewritten, options)!;
        CoopGuardianConfigStore.Load(_root, Group, loaded);
        Assert.True(loaded.GuardianCoopSkillEnabled);
        Assert.Equal("12", loaded.GuardianElementalSkillSecondInterval);

        // 联机任务的内存复制必须保留开关。
        var runtime = JsonSerializer.Deserialize<PathingPartyConfig>(JsonSerializer.Serialize(loaded, options), options)!;
        Assert.True(runtime.CloneForSoloTask().GuardianCoopSkillEnabled);
    }

    [Fact]
    public void GroupFilesAreIndependentAndExplicitOffWinsOverStaleInlineValue()
    {
        CoopGuardianConfigStore.Save(_root, Group, true);
        CoopGuardianConfigStore.Save(_root, "第二组", true);
        CoopGuardianConfigStore.Save(_root, Group, false);
        var config = new PathingPartyConfig { GuardianCoopSkillEnabled = true };
        CoopGuardianConfigStore.Load(_root, Group, config);
        Assert.False(config.GuardianCoopSkillEnabled);
        CoopGuardianConfigStore.Remove(_root, Group);
        Assert.False(File.Exists(FilePath));
        CoopGuardianConfigStore.Load(_root, "第二组", config);
        Assert.True(config.GuardianCoopSkillEnabled);
    }

    [Fact]
    public void RemoteEditorReceivesTargetSwitchWithoutPuttingItInGroupFile()
    {
        var group = new ScriptGroup { Name = Group };
        group.Config.PathingConfig.GuardianCoopSkillEnabled = true;
        CoopGuardianConfigStore.Save(_root, Group, true);
        var disk = group.ToJson();
        Assert.DoesNotContain("guardianCoopSkillEnabled", disk);
        var remote = CoopGuardianConfigStore.ForRemoteEdit(_root, Group, disk);
        var edited = ScriptGroup.FromJson(remote, loadLocalSettings: false);
        Assert.True(edited.Config.PathingConfig.GuardianCoopSkillEnabled);
        Assert.DoesNotContain("guardianCoopSkillEnabled", edited.ToJson());
    }

    [Theory]
    [InlineData("{invalid")]
    [InlineData("{}")]
    public void BrokenFileDoesNotBreakGroupAndIsBackedUpBeforeReplacement(string broken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, broken);
        var config = new PathingPartyConfig { GuardianCoopSkillEnabled = true };
        CoopGuardianConfigStore.Load(_root, Group, config);
        Assert.True(config.GuardianCoopSkillEnabled);
        Assert.Equal(broken, File.ReadAllText(FilePath));
        CoopGuardianConfigStore.Save(_root, Group, true);
        Assert.Equal(broken, File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "*.bak", SearchOption.AllDirectories))));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("../config")]
    [InlineData(@"..\config")]
    public void InvalidGroupNameCannotEscapeFolder(string name)
    {
        Assert.Throws<ArgumentException>(() => CoopGuardianConfigStore.Save(_root, name, true));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
