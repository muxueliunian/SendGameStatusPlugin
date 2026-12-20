using MessagePack;

namespace SendGameStatusPlugin;

/// <summary>
/// 台服仍有的两个主页字段在宿主生成的 Gallop DTO 中已被跳过。
/// 只按字段名补读等级和禁用指令，不持有原始包或 HTTP 头。
/// </summary>
internal sealed record PioneerHomeFields(Dictionary<int, int> Levels, int[] Disabled)
{
    public static PioneerHomeFields? Read(ReadOnlyMemory<byte> packet)
    {
        var root = new MessagePackReader(packet);
        if (!Field(root, "data", out var data))
            return null;
        if (Field(data, "single_mode_start_common", out var common)
            || Field(data, "single_mode_load_common", out common))
            data = common;

        if (!Field(data, "home_info", out var home)
            || !Field(home, "command_info_array", out var commands))
            return null;

        Dictionary<int, int> levels = [];
        var count = commands.ReadArrayHeader();
        for (var i = 0; i < count; i++)
        {
            if (Field(commands, "command_id", out var id) && Field(commands, "level", out var level))
                levels[id.ReadInt32()] = level.ReadInt32();
            commands.Skip();
        }
        var disabled = Field(home, "disable_command_id_array", out var ids)
            ? MessagePackSerializer.Deserialize<int[]>(ref ids, MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData))
            : [];
        return new(levels, disabled);
    }

    // reader 按值传入，查找不改变调用者的游标。空对象在部分端点编码为 []。
    static bool Field(MessagePackReader reader, string name, out MessagePackReader value)
    {
        if (reader.NextMessagePackType == MessagePackType.Map)
        {
            var count = reader.ReadMapHeader();
            for (var i = 0; i < count; i++)
            {
                if (reader.ReadString() == name)
                {
                    value = reader;
                    return !value.TryReadNil();
                }
                reader.Skip();
            }
        }
        value = default;
        return false;
    }
}
