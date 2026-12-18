using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NTLauncher.Search;

namespace Moying.IndexService;

// 只读文件系统控制码：不创建、清除或调整 USN 日志。无法使用时交回普通索引。
internal sealed class NtfsDirectories : IDisposable
{
    private const uint EnumerateMft = 0x900b3, QueryJournal = 0x900f4, ReadJournal = 0x900bb;
    private const ulong RecordMask = 0x0000FFFFFFFFFFFF;
    private readonly SafeFileHandle volume;
    private readonly string root;
    private readonly byte[] page = new byte[1024 * 1024];
    private readonly CancellationToken token;
    [StructLayout(LayoutKind.Sequential)]
    private struct IdDescriptor { public int Size, Type; public ulong Id, Reserved; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string file, uint access, FileShare share, nint sa, uint mode, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[]? input, int length,
        [Out] byte[] data, int size, out int bytes, nint overlapped);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string path, StringBuilder name, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle file, ref IdDescriptor id, int access, FileShare share, nint sa, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder buffer, uint length, int flags);

    internal NtfsDirectories(char letter, Guid expected, CancellationToken token)
    {
        if (letter is < 'A' or > 'Z') { throw new InvalidDataException(); }
        root = letter + @":\";
        var drive = new DriveInfo(root);
        var name = new StringBuilder(64);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS" ||
            !GetVolumeNameForVolumeMountPoint(root, name, name.Capacity) ||
            !name.ToString().Equals(@"\\?\Volume{" + expected + @"}\", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException();
        }
        this.token = token;
        volume = CreateFile(name.ToString().TrimEnd('\\'), 0x80000000, FileShare.ReadWrite | FileShare.Delete, 0, 3, 0, 0);
        if (volume.IsInvalid) { throw new Win32Exception(); }
    }

    private int Io(uint code, byte[]? input, int size = 0)
    {
        token.ThrowIfCancellationRequested();
        if (DeviceIoControl(volume, code, input, input?.Length ?? 0, page, size > 0 ? size : page.Length, out int bytes, 0)) { return bytes; }
        int error = Marshal.GetLastWin32Error();
        if (code == EnumerateMft && error == 38) { return 0; }
        throw new Win32Exception(error);
    }

    // 仅按 V2 的布局读取记录。遇到未知版本或断裂记录时不能继续推进检查点。
    internal static int ParsePage(byte[] buffer, int bytes, Action<ulong, ulong, uint, string?> visit, bool names)
    {
        if (bytes < 8 || bytes > buffer.Length) { throw new InvalidDataException(); }
        int count = 0;
        for (int at = 8; at < bytes;)
        {
            var record = buffer.AsSpan(at, bytes - at);
            if (record.Length < 60) { throw new InvalidDataException(); }
            int size = BinaryPrimitives.ReadInt32LittleEndian(record);
            if (size < 60 || size > record.Length || BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) != 2)
            {
                throw new InvalidDataException();
            }
            var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(record[52..]);
            if (!names || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            {
                string? name = null;
                if (names)
                {
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(record[56..]);
                    int start = BinaryPrimitives.ReadUInt16LittleEndian(record[58..]);
                    if (length == 0 || length % 2 != 0 || start < 60 || start + length > size) { throw new InvalidDataException(); }
                    name = Encoding.Unicode.GetString(record.Slice(start, length));
                    if (name.AsSpan().IndexOfAny('\\', '/', ':') >= 0 || name == "..") { throw new InvalidDataException(); }
                }
                visit(BinaryPrimitives.ReadUInt64LittleEndian(record[8..]), BinaryPrimitives.ReadUInt64LittleEndian(record[16..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(record[40..]), name);
                count++;
            }
            at += size;
        }
        return count;
    }

    public DirectoryUpdate Read(JournalPoint previous, Action<Action> asUser)
    {
        if (Io(QueryJournal, null) < 32) { throw new InvalidDataException(); }
        long first = BitConverter.ToInt64(page, 8);
        var current = new JournalPoint(BitConverter.ToUInt64(page, 0), BitConverter.ToInt64(page, 16));
        // 即使在枚举过程中还有文件写入，也只提交枚举开始前的游标，宁可重复消费，不允许漏掉变更。
        if (previous.Id != 0 && previous.Id == current.Id && previous.Next >= first && previous.Next <= current.Next)
        {
            var delta = ReadDelta(previous, current, asUser);
            if (delta != null) { return delta; }
        }
        return Enumerate(current, asUser);
    }

    private DirectoryUpdate Enumerate(JournalPoint current, Action<Action> asUser)
    {
        var children = new Dictionary<ulong, List<(ulong Id, string Name)>>();
        var request = new byte[24];
        BitConverter.TryWriteBytes(request.AsSpan(16), long.MaxValue);
        ulong rootId = 0;
        void Collect(ulong id, ulong parent, uint _, string? name)
        {
            if ((parent & RecordMask) == 5) { rootId = parent; }
            if (id == parent || name == ".") { return; }
            if (!children.TryGetValue(parent, out var list)) { children[parent] = list = []; }
            list.Add((id, name!));
        }
        int size;
        while ((size = Io(EnumerateMft, request)) != 0)
        {
            ParsePage(page, size, Collect, true);
            if (BitConverter.ToUInt64(page) <= BitConverter.ToUInt64(request)) { throw new InvalidDataException(); }
            page.AsSpan(0, 8).CopyTo(request);
        }
        if (rootId == 0) { throw new InvalidDataException(); }
        var result = new List<string>();
        asUser(() =>
        {
            // 系统身份只负责枚举。必须按请求者身份检查整条目录链，管道不能传出未授权路径或原始记录。
            var verified = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<(ulong Id, string Path)>();
            pending.Push((rootId, root));
            while (pending.TryPop(out var dir))
            {
                token.ThrowIfCancellationRequested();
                if (!SearchAccess.CanList(dir.Path, root, verified)) { continue; }
                result.Add(dir.Path);
                if (!children.Remove(dir.Id, out var list)) { continue; }
                foreach (var child in list) { pending.Push((child.Id, Path.Combine(dir.Path, child.Name))); }
            }
        });
        return new DirectoryUpdate(true, current, result.ToArray());
    }

    private DirectoryUpdate? ReadDelta(JournalPoint previous, JournalPoint current, Action<Action> asUser)
    {
        var request = new byte[40];
        BitConverter.TryWriteBytes(request.AsSpan(8), uint.MaxValue);
        BitConverter.TryWriteBytes(request.AsSpan(32), previous.Id);
        long cursor = previous.Next;
        var parents = new HashSet<ulong>();
        while (cursor < current.Next)
        {
            BitConverter.TryWriteBytes(request.AsSpan(), cursor);
            int bytes = Io(ReadJournal, request);
            ParsePage(page, bytes, (_, parent, _, _) =>
            {
                // 对改名的旧、新父目录以及安全属性、硬链接变动所在的目录统一重新列举。
                // 缓存载入和本次输出各自核实访问权限，无需因无关文件的属性变化重扫整卷。
                if (parent != 0) { parents.Add(parent); }
            }, false);
            long next = BitConverter.ToInt64(page);
            if (next <= cursor || parents.Count > 50000) { return null; }
            cursor = next;
        }

        var result = new List<string>();
        var path = new StringBuilder(32768);
        var resolved = new Dictionary<ulong, string>();
        var verified = new HashSet<string>(StringComparer.Ordinal);
        foreach (ulong id in parents)
        {
            token.ThrowIfCancellationRequested();
            string? folder = ResolveDirectory(id, path) ?? ResolveRecord(id, resolved);
            if (folder == null) { continue; }
            asUser(() => { if (SearchAccess.CanList(folder, root, verified)) { result.Add(folder); } });
        }
        return new DirectoryUpdate(false, current, result.ToArray());
    }

    private string? ResolveDirectory(ulong id, StringBuilder path)
    {
        if ((id & RecordMask) == 5) { return root; }
        var descriptor = new IdDescriptor { Id = id, Size = Marshal.SizeOf<IdDescriptor>() };
        using var handle = OpenFileById(volume, ref descriptor, 0, FileShare.ReadWrite | FileShare.Delete, 0, 0x02200000);
        if (handle.IsInvalid) { return null; }
        uint length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity) { return null; }
        string value = path.ToString();
        return value.StartsWith(@"\\?\" + root, StringComparison.OrdinalIgnoreCase) ? value[4..] : null;
    }

    // 卷中还会有已删除、暂时被独占或无法按 ID 打开的目录。只定位该条 MFT 及其祖先，
    // 校验含序列号的完整引用，避免把回收后复用的记录当成旧目录。删除由上级目录变更和缓存校验覆盖。
    private string? ResolveRecord(ulong id, Dictionary<ulong, string> resolved)
    {
        var request = new byte[24];
        BitConverter.TryWriteBytes(request.AsSpan(16), long.MaxValue);
        var stack = new Stack<(ulong Id, string Name)>();
        string? path;
        while (!resolved.TryGetValue(id, out path))
        {
            if ((id & RecordMask) == 5) { path = root; break; }
            if ((id & RecordMask) < 16 || stack.Count > 1024) { return null; }
            BitConverter.TryWriteBytes(request.AsSpan(), id & RecordMask);
            int bytes = Io(EnumerateMft, request, 4096);
            if (bytes < 68 || BitConverter.ToUInt64(page, 16) != id) { return null; }
            int size = BitConverter.ToInt32(page, 8);
            if (size < 60 || size > bytes - 8) { throw new InvalidDataException(); }
            ulong parent = 0;
            ParsePage(page, size + 8, (frn, ancestor, _, name) =>
            {
                stack.Push((frn, name!));
                parent = ancestor;
            }, true);
            if (parent == 0 || parent == id) { return null; }
            id = parent;
        }
        while (stack.TryPop(out var part))
        {
            path = Path.Combine(path, part.Name);
            resolved[part.Id] = path;
        }
        return path;
    }

    public void Dispose() => volume.Dispose();
}
