namespace NTLauncher.Search;

// 游标按卷保存，只有日志 ID 相同且记录连续时才有效。
internal readonly record struct JournalPoint(ulong Id, long Next);
internal sealed record DirectoryUpdate(bool Full, JournalPoint Point, string[] Folders);

internal static class IndexProtocol
{
    internal const string Service = "MoyingIndex";
    internal const string Pipe = "Moying.Index.v1";
    internal const int Magic = 0x4D590101;
    internal const int MaxFolders = 4_000_000;

    public static void Write(BinaryWriter writer, DirectoryUpdate data)
    {
        writer.Write(Magic);
        writer.Write(data.Full);
        writer.Write(data.Point.Id);
        writer.Write(data.Point.Next);
        writer.Write(data.Folders.Length);
        foreach (var path in data.Folders) { writer.Write(path); }
        writer.Flush();
    }

    public static DirectoryUpdate Read(BinaryReader reader, string root)
    {
        if (reader.ReadInt32() != Magic) { throw new InvalidDataException("快速索引服务版本不匹配"); }
        bool full = reader.ReadBoolean();
        var point = new JournalPoint(reader.ReadUInt64(), reader.ReadInt64());
        int count = reader.ReadInt32();
        if (count < 0 || count > MaxFolders || (full && count == 0)) { throw new InvalidDataException(); }
        var folders = new string[count];
        for (int i = 0; i < count; i++)
        {
            var path = reader.ReadString();
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || path.AsSpan(2).Contains(':') ||
                path != Path.GetFullPath(path)) { throw new InvalidDataException(); }
            folders[i] = path;
        }
        return new DirectoryUpdate(full, point, folders);
    }
}
