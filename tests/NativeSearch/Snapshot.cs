using System.Security.Cryptography;
using System.Text;
using NTLauncher.Search;

namespace NativeSearch;

// 只为本轮对照冻结相同的顺序和访问范围。正式缓存只有读取入口，任何一盘校验失败均停止比较。
internal static class Snapshot
{
    internal const int BlockSize = 512;
    internal const int MaxBytes = 256 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Prepare(string work, string install)
    {
        string key = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(install)).ToUpperInvariant())))[..16];
        var storage = new SearchStorage(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Moying", "Search", key));
        if (!storage.Started) { throw new InvalidOperationException("缺少已启用的本地搜索配置"); }
        var options = storage.Load();
        var exclusions = new SearchExclusions(options);
        var volumes = SearchVolume.Connected().Where(v => !v.Portable && options.Includes(v)).OrderBy(v => v.Root).ToArray();
        if (volumes.Length == 0) { throw new InvalidDataException(); }
        using var stream = new FileStream(Path.Combine(work, "data.snap"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        using var output = new BinaryWriter(stream);
        using var csv = new StreamWriter(new FileStream(Path.Combine(work, "input.efu"), FileMode.CreateNew, FileAccess.Write, FileShare.None),
            new UTF8Encoding(true), 1 << 20);
        csv.WriteLine("Filename,Size,Date Modified,Date Created,Attributes");
        using var buffer = new MemoryStream();
        using var block = new BinaryWriter(buffer, Utf8);
        int count = 0, groups = 0, files = 0, dirs = 0, skipped = 0;
        void Flush()
        {
            if (count == 0) { return; }
            int length = checked((int)buffer.Position);
            buffer.Position = 0;
            block.Write(count);
            if (length > MaxBytes) { throw new InvalidDataException(); }
            output.Write(length);
            output.Write(buffer.GetBuffer(), 0, length);
            buffer.Position = 0;
            count = 0;
        }
        foreach (var volume in volumes)
        {
            int prior = groups;
            var verified = new HashSet<string>(StringComparer.Ordinal);
            storage.Read(volume, options, folder =>
            {
                // 沿用 SearchIndex.Load 的逐级授权。临时结果只含本用户可列举且未排除的目录。
                if (SearchOptions.Under(folder.Path, storage.DirectoryPath) ||
                    exclusions.Matches(folder.Path) ||
                    !SearchAccess.CanList(folder.Path, volume.Root, verified))
                {
                    skipped++;
                    return;
                }
                if (count == 0) { block.Write(0); }
                block.Write(folder.Path);
                block.Write(folder.Entries.Length);
                foreach (ref readonly var item in folder.Entries.AsSpan())
                {
                    block.Write(item.Name);
                    block.Write(item.Data);
                    // 所有文本字段加引号，未记录文件大小时留空。只传元数据，不打开原文件。
                    csv.Write('"');
                    csv.Write(folder.Path.Replace("\"", "\"\""));
                    if (!Path.EndsInDirectorySeparator(folder.Path)) { csv.Write('\\'); }
                    csv.Write(item.Name.Replace("\"", "\"\""));
                    csv.Write("\",,");
                    if (item.Ticks >= DateTime.FromFileTimeUtc(0).Ticks) { csv.Write(new DateTime(item.Ticks, DateTimeKind.Utc).ToFileTimeUtc()); }
                    csv.WriteLine(item.IsDirectory ? ",,16" : ",,32");
                    if (item.IsDirectory) { dirs++; } else { files++; }
                }
                groups++;
                if (++count == BlockSize) { Flush(); }
            }, default);
            if (prior == groups) { throw new InvalidDataException("未读到匹配的卷缓存"); }
        }
        Flush();
        output.Write(0);
        output.Write(groups);
        output.Write(files + dirs);
        if (!storage.Load().SameScope(options)) { throw new InvalidDataException("索引范围已改变"); }
        Console.WriteLine($"source volumes={volumes.Length} groups={groups} files={files} dirs={dirs} rows={files + dirs} skipped={skipped}");
    }

    internal static int Load(string work, Action<int, byte[], int> consume)
    {
        using var file = new BinaryReader(new FileStream(Path.Combine(work, "data.snap"), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20));
        byte[] buf = [];
        int n = 0, groups = 0, size;
        while ((size = file.ReadInt32()) != 0)
        {
            if (size < 4 || size > MaxBytes || groups % BlockSize != 0) { throw new InvalidDataException(); }
            if (buf.Length < size) { buf = new byte[Math.Max(1 << 20, size)]; }
            file.BaseStream.ReadExactly(buf.AsSpan(0, size));
            int entries = BitConverter.ToInt32(buf);
            if (entries is < 1 or > BlockSize) { throw new InvalidDataException(); }
            groups = checked(groups + entries);
            consume(n++, buf, size);
        }
        if (file.ReadInt32() != groups || groups == 0) { throw new InvalidDataException(); }
        int rows = file.ReadInt32();
        if (rows <= 0 || file.BaseStream.Position != file.BaseStream.Length) { throw new InvalidDataException(); }
        return rows;
    }

    internal static SearchFolder[] Decode(byte[] buffer, int length)
    {
        using var input = new BinaryReader(new MemoryStream(buffer, 0, length, false), Utf8);
        int n = input.ReadInt32();
        if (n is < 1 or > BlockSize) { throw new InvalidDataException(); }
        var folders = new SearchFolder[n];
        for (int g = 0; g < n; g++)
        {
            string path = input.ReadString();
            int count = input.ReadInt32();
            if (count < 0 || count > (length - input.BaseStream.Position) / 10) { throw new InvalidDataException(); }
            var items = new IndexedName[count];
            for (int j = 0; j < count; j++) { items[j] = new IndexedName(input.ReadString(), input.ReadInt64()); }
            folders[g] = new SearchFolder(path, items);
        }
        if (input.BaseStream.Position != length) { throw new InvalidDataException(); }
        return folders;
    }
    internal static byte[] Encode(SearchFolder[] folders)
    {
        using var bytes = new MemoryStream();
        Encode(folders, bytes);
        return bytes.ToArray();
    }
    internal static void Encode(SearchFolder[] folders, MemoryStream bytes)
    {
        bytes.SetLength(0);
        using var writer = new BinaryWriter(bytes, Utf8, true);
        writer.Write(folders.Length);
        foreach (var f in folders)
        {
            writer.Write(f.Path);
            writer.Write(f.Entries.Length);
            foreach (var e in f.Entries) { writer.Write(e.Name); writer.Write(e.Data); }
        }
    }
}
