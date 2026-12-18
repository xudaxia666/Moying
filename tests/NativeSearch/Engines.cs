using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NTLauncher.Search;

namespace NativeSearch;

internal interface IEngine : IDisposable
{
    int Count { get; }
    int Names { get; }
    void Set(int block, byte[] data, int length);
    void Search(string text, SearchKind kind);
    int Read(int start, FileHit[] result);
    // 基准中模拟一个目录里文件修改时间变化。两端从相同的托管目录元数据开始。
    void Update(int block, SearchFolder[] changed, int directory);
}

// 单一所有者按序发起搜索和取页，调用下次 Search/Set 后旧排名失效。
internal sealed class Native : SafeHandleZeroOrMinusOneIsInvalid, IEngine
{
    private const string Dll = "moying_search.dll";
    [DllImport(Dll)] private static extern IntPtr my_create();
    [DllImport(Dll)] private static extern void my_destroy(IntPtr engine);
    [DllImport(Dll)] private static extern int my_set(Native engine, int block, byte[] input, int len);
    [DllImport(Dll)] private static extern int my_search(Native engine, byte[] term, int len, SearchKind kind, int namesOnly, out int names);
    [DllImport(Dll)] private static extern int my_page(Native engine, int first, int count, [Out] byte[] buffer, int capacity);
    [DllImport(Dll)] private static extern int my_ids(Native engine, int first, [Out] ulong[] ids, int count);
    private byte[] buffer = new byte[64 * 1024];
    private readonly MemoryStream updateBuffer = new();
    public int Count { get; private set; }
    public int Names { get; private set; }
    public bool NamesOnly { get; set; }
    public Native() : base(true)
    {
        SetHandle(my_create());
        if (IsInvalid) { throw new InvalidOperationException("无法创建 Rust 引擎"); }
    }
    protected override bool ReleaseHandle() { my_destroy(handle); return true; }
    public void Set(int block, byte[] data, int length)
    {
        if ((uint)length > data.Length) { throw new ArgumentOutOfRangeException(nameof(length)); }
        int rows = my_set(this, block, data, length);
        if (rows < 0) { throw new InvalidDataException("Rust 拒绝索引块"); }
        Count = Names = 0;
    }
    public void Search(string text, SearchKind kind)
    {
        var term = Snapshot.Utf8.GetBytes(text);
        Count = my_search(this, term, term.Length, kind, NamesOnly ? 1 : 0, out int names);
        if (Count < 0) { throw new InvalidOperationException("Rust 查询失败"); }
        Names = names;
    }
    public int Ids(int start, ulong[] ids)
    {
        int read = my_ids(this, start, ids, ids.Length);
        if (read < 0) { throw new InvalidDataException(); }
        return read;
    }
    private string ReadString(ref int cursor, int length)
    {
        int n = BitConverter.ToInt32(buffer, cursor);
        cursor += 4;
        if (n < 0 || n > length - cursor) { throw new InvalidDataException(); }
        string s = Snapshot.Utf8.GetString(buffer, cursor, n);
        cursor += n;
        return s;
    }
    public int Read(int start, FileHit[] result)
    {
        if (start < 0 || start > Count || result.Length > 256) { throw new ArgumentOutOfRangeException(); }
        int take = Math.Min(Count - start, result.Length);
        if (take == 0) { return 0; }
        int size = my_page(this, start, take, buffer, buffer.Length);
        if (size > buffer.Length && size <= (1 << 27))
        {
            buffer = new byte[size];
            size = my_page(this, start, take, buffer, buffer.Length);
        }
        if (size < 0 || size > buffer.Length) { throw new InvalidDataException(); }
        int p = 0;
        for (int j = 0; j < take; j++)
        {
            string path = ReadString(ref p, size);
            string name = ReadString(ref p, size);
            if (p + 8 > size) { throw new InvalidDataException(); }
            result[j] = new FileHit(path, new IndexedName(name, BitConverter.ToInt64(buffer, p)));
            p += 8;
        }
        if (p != size) { throw new InvalidDataException(); }
        return take;
    }
    public void Update(int block, SearchFolder[] changed, int directory)
    {
        // 重用单块发送缓冲，避免高频写入时在托管堆反复复制整块大数组。
        Snapshot.Encode(changed, updateBuffer);
        Set(block, updateBuffer.GetBuffer(), checked((int)updateBuffer.Length));
    }
}

internal sealed class Managed : IEngine
{
    private readonly Dictionary<char, Dictionary<string, SearchFolder>> maps = [];
    private readonly Dictionary<char, SearchFolder[]> frozen = [];
    private SearchRows? result;
    public SearchFolder[] Folders { get; private set; } = [];
    public int Count => result!.Count;
    public int Names => result!.NameCount;
    public void Set(int block, byte[] data, int length)
    {
        foreach (var f in Snapshot.Decode(data, length))
        {
            if (!maps.TryGetValue(f.Path[0], out var map)) { maps[f.Path[0]] = map = new(StringComparer.Ordinal); }
            map.Add(f.Path, f);
        }
    }
    public void Freeze()
    {
        foreach (var (disk, map) in maps) { frozen[disk] = map.Values.ToArray(); }
        Combine();
    }
    private void Combine() => Folders = frozen.Count == 1 ? frozen.Values.First() : frozen.Values.SelectMany(v => v).ToArray();
    public void Search(string text, SearchKind kind)
    {
        result = new FileQuery(text, kind).Run(Folders, default);
    }
    public FileHit At(int index) => result![index];
    public int Read(int start, FileHit[] dest)
    {
        int n = Math.Min(dest.Length, Count - start);
        for (int j = 0; j < n; j++) { dest[j] = At(start + j); }
        return n;
    }
    public void Update(int block, SearchFolder[] changed, int directory)
    {
        var f = changed[directory];
        var disk = f.Path[0];
        maps[disk][f.Path] = f;
        frozen[disk] = maps[disk].Values.ToArray();
        Combine();
    }
    public void Dispose() { }
}
