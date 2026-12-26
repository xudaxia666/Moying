using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace NTLauncher.Search;

internal sealed record SearchVolume(string Root, string Id, bool Portable, bool Ntfs)
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string path, StringBuilder name, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, int access, FileShare share, nint attributes, int mode, int flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int length,
        byte[] output, int size, out int returned, nint overlapped);

    public static SearchVolume[] Connected()
    {
        var volumes = new List<SearchVolume>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) { continue; }
                var buffer = new StringBuilder(64);
                // 用卷 GUID 区分复用同一盘符的设备；SUBST、网络映射等没有本地卷标识的入口不重复收录。
                if (!GetVolumeNameForVolumeMountPoint(drive.Name, buffer, buffer.Capacity) ||
                    !Guid.TryParse(buffer.ToString().AsSpan(11, 36), out Guid id)) { continue; }
                volumes.Add(new(drive.Name, id.ToString("N"), drive.DriveType == DriveType.Removable ||
                    IsExternal(drive.Name), drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // 插拔过程中设备可能已消失，下一轮检测再次确认。
            }
        }
        return volumes.ToArray();
    }

    private static bool IsExternal(string root)
    {
        // 外接 SSD 也可能上报 DRIVE_FIXED。读取存储总线类型，避免自动扫描 USB、SD、MMC。
        using var h = CreateFile(@"\\.\" + root[..2], 0, FileShare.ReadWrite | FileShare.Delete, 0, 3, 0, 0);
        var data = new byte[1024];
        return !h.IsInvalid && DeviceIoControl(h, 0x2d1400, new byte[12], 12, data, data.Length, out int bytes, 0)
            && bytes >= 32 && (data[10] != 0 || BitConverter.ToInt32(data, 28) is 7 or 12 or 13);
    }
}

internal sealed record SearchOptions
{
    // 0 沿用实时模式。用户设置的是普通目录变更合并周期，单位秒，最长一天。
    public const int MaxIntervalSeconds = 24 * 60 * 60;
    public int UpdateIntervalSeconds { get; init; }
    public bool Fast { get; init; }
    public string[] PortableIds { get; init; } = [];
    public string[] Excluded { get; init; } = [];
    public string[] ExcludedPatterns { get; init; } = [];
    // 用户移除最后一条默认项也属于已配置，不能下次启动又补回。
    public bool ExclusionsInitialized { get; init; }
    public IEnumerable<string> ExclusionPaths() => ExcludedPatterns.Where(p => p.StartsWith("**", StringComparison.Ordinal))
        .Concat(Excluded).Concat(ExcludedPatterns.Where(p => !p.StartsWith("**", StringComparison.Ordinal)));
    public SearchOptions WithExclusions(IEnumerable<string> values)
    {
        var items = values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return this with
        {
            ExclusionsInitialized = true,
            Excluded = items.Where(p => !SearchExclusions.Pattern(p)).ToArray(),
            ExcludedPatterns = items.Where(SearchExclusions.Pattern).ToArray()
        };
    }
    public bool SameScope(SearchOptions other) => Fast == other.Fast &&
        PortableIds.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.PortableIds) &&
        ExcludedPatterns.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.ExcludedPatterns) &&
        Excluded.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.Excluded);
    public bool Includes(SearchVolume volume) =>
        !volume.Portable || PortableIds.Contains(volume.Id, StringComparer.OrdinalIgnoreCase);

    public static bool Under(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path.Length > root.Length &&
        (Path.EndsInDirectorySeparator(root) || path[root.Length] == '\\'));
}

internal sealed partial class SearchStorage(string directory)
{
    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    private string OptionsPath => Path.Combine(DirectoryPath, "options.json");
    public bool Started => File.Exists(OptionsPath);

    public SearchOptions Load()
    {
        if (!Started) { return new(); }
        var result = JsonSerializer.Deserialize<SearchOptions>(File.ReadAllBytes(OptionsPath));
        if (result == null || result.PortableIds == null || result.Excluded == null ||
            result.ExcludedPatterns == null || result.ExcludedPatterns.Any(p => !SearchExclusions.Pattern(p)) ||
            result.Excluded.Any(p => string.IsNullOrEmpty(p) || !Path.IsPathFullyQualified(p)))
        {
            throw new InvalidDataException("搜索范围配置损坏，已停止扫描。");
        }
        return result.UpdateIntervalSeconds is < 0 or > SearchOptions.MaxIntervalSeconds
            ? result with { UpdateIntervalSeconds = 0 } : result;
    }

    public void Save(SearchOptions options)
    {
        AtomicWrite(OptionsPath, s => JsonSerializer.Serialize(s, options), true);
    }

    private readonly object logLock = new();
    internal void LogAcceleration(SearchVolume volume, string message)
    {
        // 两个卷共用一份限长日志。只写盘符、失败阶段和错误码，不写文件名、查询词或原始异常消息。
        try
        {
            lock (logLock)
            {
                Directory.CreateDirectory(DirectoryPath);
                var path = Path.Combine(DirectoryPath, "index.log");
                if (File.Exists(path) && new FileInfo(path).Length >= 256 * 1024)
                {
                    File.Move(path, path + ".1", true);
                }
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {Path.GetPathRoot(volume.Root)} {message}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 诊断写入失败不影响普通索引和自动恢复。
        }
    }

    private void AtomicWrite(string file, Action<FileStream> write, bool backup, CancellationToken token = default)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                write(stream);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            if (backup && File.Exists(file)) { File.Replace(temp, file, file + ".bak"); }
            else { File.Move(temp, file, true); }
        }
        finally { File.Delete(temp); }
    }

    private string Cache(SearchVolume volume) => Path.Combine(DirectoryPath, volume.Id + ".idx");

    // 只认本安装目录使用的卷 GUID 快照及其临时文件。保留范围设置、备份、诊断日志和未知文件。
    internal long CacheBytes(bool remove = false)
    {
        var directory = new DirectoryInfo(DirectoryPath);
        if (!directory.Exists) { return 0; }
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) { throw new IOException("索引目录为链接，已跳过清理。"); }
        long bytes = 0;
        foreach (var file in directory.EnumerateFiles("*.idx*"))
        {
            var parts = file.Name.Split('.');
            if ((parts is not [_, "idx"] && !(parts is [_, "idx", _, "tmp"] && Guid.TryParseExact(parts[2], "N", out _))) ||
                !Guid.TryParseExact(parts[0], "N", out _) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) { continue; }
            long size = file.Length;
            if (remove) { file.Delete(); }
            bytes += size;
        }
        return bytes;
    }
    private const int Format = 0x4D590201;
    private static string Scope(SearchOptions value) => string.Join('|', value.ExclusionPaths());

    public void Write(SearchVolume volume, SearchOptions options, SearchFolder[] folders, JournalPoint journal,
        CancellationToken token)
    {
        AtomicWrite(Cache(volume), stream =>
        {
            using var w = new BinaryWriter(stream, Encoding.UTF8, true);
            w.Write(Format);
            w.Write(volume.Id);
            w.Write(Scope(options));
            w.Write(journal.Id);
            w.Write(journal.Next);
            w.Write(folders.Length);
            foreach (var f in folders)
            {
                token.ThrowIfCancellationRequested();
                w.Write(Path.GetRelativePath(volume.Root, f.Path));
                w.Write(f.Entries.Length);
                foreach (var row in f.Entries)
                {
                    w.Write(row.Name);
                    w.Write(row.Data);
                }
            }
            w.Write(Format);
        }, false, token);
    }

    public JournalPoint Read(SearchVolume volume, SearchOptions options, Action<SearchFolder> receive, CancellationToken token)
    {
        var file = Cache(volume);
        if (!File.Exists(file)) { return default; }
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
        using var r = new BinaryReader(stream, new UTF8Encoding(false, true));
        if (r.ReadInt32() != Format || r.ReadString() != volume.Id || r.ReadString() != Scope(options)) { return default; }
        var point = new JournalPoint(r.ReadUInt64(), r.ReadInt64());
        int count = r.ReadInt32();
        if (count < 0 || count > stream.Length / 5) { throw new InvalidDataException(); }
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            string rel = r.ReadString();
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rel, volume.Root));
            if (!SearchOptions.Under(folder, volume.Root) || rel.Contains(':') || Path.IsPathRooted(rel))
            {
                throw new InvalidDataException();
            }
            int length = r.ReadInt32();
            if (length < 0 || length > (stream.Length - stream.Position) / 10 || length > 16000000) { throw new InvalidDataException(); }
            var items = new IndexedName[length];
            for (int j = 0; j < length; j++)
            {
                string name = r.ReadString();
                var row = new IndexedName(name, r.ReadInt64());
                if (name.Length == 0 || name is "." or ".." || name.AsSpan().IndexOfAny('\\', '/', ':') >= 0 ||
                    row.Ticks > DateTime.MaxValue.Ticks) { throw new InvalidDataException(); }
                items[j] = row;
            }
            receive(new SearchFolder(folder, items));
        }
        if (r.ReadInt32() != Format || stream.Position != stream.Length) { throw new InvalidDataException(); }
        return point;
    }
}
