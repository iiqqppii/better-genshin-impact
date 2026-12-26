using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

// 只分离写到本机 User 的设置。内存克隆、配置组复制和传输仍使用完整的 AutoFightConfig。
internal sealed class ServantConfigStore
{
    private readonly JsonSerializerOptions _servant;
    private readonly string _defaults;
    private readonly Action<Exception> _warn;
    public JsonSerializerOptions MainOptions { get; }

    public ServantConfigStore(JsonSerializerOptions options, Action<Exception> warn)
    {
        MainOptions = Filter(options, false);
        _servant = Filter(options, true);
        _defaults = Snapshot(new AutoFightConfig());
        _warn = warn;
    }

    private static JsonSerializerOptions Filter(JsonSerializerOptions options, bool servantOnly)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(AutoFightConfig)) return;
            for (int i = info.Properties.Count - 1; i >= 0; i--)
            {
                bool servant = info.Properties[i].Name.StartsWith("Servant", StringComparison.OrdinalIgnoreCase);
                if (servant != servantOnly) info.Properties.RemoveAt(i);
            }
        });
        return new JsonSerializerOptions(options) { TypeInfoResolver = resolver };
    }

    public string Snapshot(AutoFightConfig config) => JsonSerializer.Serialize(config, _servant);

    private static string FileName(string root, string? group)
    {
        if (group == null) return Path.Combine(root, "Servant", "global.json");
        if (string.IsNullOrWhiteSpace(group) || group.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            group.Contains('/') || group.Contains('\\'))
            throw new ArgumentException("仆人设置的配置组名称无效", nameof(group));
        return Path.Combine(root, "Servant", "Groups", group + ".json");
    }

    public void Load(string root, AutoFightConfig config, string? group = null)
    {
        try
        {
            var file = FileName(root, group);
            // 旧 fork 的内联字段已经由原反序列化流程读入，首次迁移无需手工重填。
            if (!File.Exists(file))
            {
                Save(root, Snapshot(config), group);
                return;
            }
            var saved = JsonSerializer.Deserialize<AutoFightConfig>(File.ReadAllText(file), _servant)
                        ?? throw new JsonException("仆人设置为空");
            foreach (var field in _servant.GetTypeInfo(typeof(AutoFightConfig)).Properties)
                field.Set!(config, field.Get!(saved));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // 独立文件损坏不能导致整个 config.json 或配置组被当作损坏。
            _warn(e);
        }
    }

    public void Save(string root, string snapshot, string? group = null)
    {
        var file = FileName(root, group);
        if (File.Exists(file))
        {
            var current = File.ReadAllText(file);
            if (current == snapshot) return;
            try
            {
                if (JsonSerializer.Deserialize<AutoFightConfig>(current, _servant) == null)
                    throw new JsonException("仆人设置为空");
            }
            catch (JsonException)
            {
                // 主配置的普通保存也会经过这里，损坏的独立文件先备份再替换。
                File.Copy(file, $"{file}.{Guid.NewGuid():N}.bak");
            }
        }
        else if (snapshot == _defaults) return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, snapshot);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
