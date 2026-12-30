using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.Core.Script.Group;

internal static class CoopGuardianConfigStore
{
    private sealed record Settings([property: JsonRequired] bool GuardianCoopSkillEnabled);

    // 仅过滤配置组文件。配置组复制、联机锄地克隆及远程编辑仍需要完整的 PathingPartyConfig。
    internal static readonly JsonSerializerOptions GroupOptions = ForDisk(ConfigService.JsonOptions);
    internal static readonly JsonSerializerOptions LocalOptions = ForDisk(ConfigService.ServantFiles.MainOptions);

    private static JsonSerializerOptions ForDisk(JsonSerializerOptions options)
    {
        var resolver = options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
        return new JsonSerializerOptions(options)
        {
            TypeInfoResolver = resolver.WithAddedModifier(info =>
            {
                if (info.Type != typeof(PathingPartyConfig)) return;
                foreach (var property in info.Properties)
                    if (property.Name.Equals(nameof(PathingPartyConfig.GuardianCoopSkillEnabled), StringComparison.OrdinalIgnoreCase))
                        property.ShouldSerialize = static (_, _) => false;
            })
        };
    }

    private static string FileName(string root, string group)
    {
        if (!GroupConfigWriteContract.IsValidGroupName(group))
            throw new ArgumentException("联机放e设置的配置组名称无效", nameof(group));
        return Path.Combine(root, "CoopGuardian", "Groups", group + ".json");
    }

    private static bool Parse(string json) =>
        (JsonSerializer.Deserialize<Settings>(json, ConfigService.JsonOptions)
            ?? throw new JsonException("联机放e设置为空")).GuardianCoopSkillEnabled;

    private static bool? ReadOrMigrate(string root, string group, bool inlineEnabled)
    {
        try
        {
            var file = FileName(root, group);
            if (File.Exists(file)) return Parse(File.ReadAllText(file));
            // 首次读取旧版内联开关时迁移。损坏的文件留到用户下次保存时再备份。
            if (inlineEnabled) Save(root, group, true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Serilog.Log.Warning(e, "读取配置组 {Group} 的联机放e设置失败，保留当前值", group);
            return null;
        }
    }

    internal static void Load(string root, string group, PathingPartyConfig config)
    {
        if (ReadOrMigrate(root, group, config.GuardianCoopSkillEnabled) is { } enabled)
            config.GuardianCoopSkillEnabled = enabled;
    }

    // 远程编辑器读取目标端的开关，原文件字节仍用于修订校验。
    internal static string ForRemoteEdit(string root, string group, string json)
    {
        if (ReadOrMigrate(root, group, inlineEnabled: false) is not { } enabled) return json;
        var document = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        if (document?["config"]?["pathingConfig"] is not JsonObject party) return json;
        party["guardianCoopSkillEnabled"] = enabled;
        return document.ToJsonString(ConfigService.JsonOptions);
    }

    internal static void Save(string root, string group, bool enabled)
    {
        var file = FileName(root, group);
        if (File.Exists(file))
        {
            try
            {
                if (Parse(File.ReadAllText(file)) == enabled) return;
            }
            catch (JsonException)
            {
                File.Copy(file, $"{file}.{Guid.NewGuid():N}.bak");
            }
        }
        else if (!enabled) return;

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new Settings(enabled), ConfigService.JsonOptions));
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static void Remove(string root, string group)
    {
        try
        {
            var file = FileName(root, group);
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Serilog.Log.Warning(e, "清理配置组 {Group} 的联机放e设置失败", group);
        }
    }
}
