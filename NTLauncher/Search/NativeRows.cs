using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace NTLauncher.Search;

// 每次查询独占结果句柄。窗口只保存当前页，后台更新既不改变页内行号，也不需要复制整个索引。
internal sealed class NativeRows : SafeHandleZeroOrMinusOneIsInvalid, ISearchRows
{
    private const string Dll = NativeCatalog.Dll;
    [DllImport(Dll)] private static extern nint my_create();
    [DllImport(Dll)] private static extern void my_destroy(nint view);
    [DllImport(Dll)] private static extern int my_capture(NativeRows view, NativeCatalog store);
    [DllImport(Dll)] private static extern nint my_signal();
    [DllImport(Dll)] private static extern void my_cancel(nint signal);
    [DllImport(Dll)] private static extern void my_release_signal(nint signal);
    [DllImport(Dll)] private static extern int my_query(NativeRows view, byte[] text, int length, SearchKind kind,
        nint signal, out int names);
    [DllImport(Dll)] private static extern int my_page(NativeRows view, int first, int count, [Out] byte[] buffer, int capacity);
    [DllImport(Dll)] private static extern int my_locate(NativeRows view, byte[] path, int length);
    private readonly FileHit[] page = new FileHit[64];
    private byte[] buffer = new byte[16 * 1024];
    private int first = -1;
    public int NameCount { get; private set; }
    public int Count { get; private set; }

    internal NativeRows(IEnumerable<SearchIndex> volumes) : base(true)
    {
        SetHandle(my_create());
        try
        {
            foreach (var volume in volumes) { NativeCatalog.Check(my_capture(this, volume.Native!)); }
        }
        catch { Dispose(); throw; }
    }
    protected override bool ReleaseHandle() { my_destroy(handle); return true; }

    internal NativeRows Run(string text, SearchKind kind, CancellationToken token)
    {
        var signal = my_signal();
        try
        {
            token.ThrowIfCancellationRequested();
            // 注销并等取消回调退出后才能释放对应信号，防止下一轮复用地址后收到上轮的取消。
            using var cancel = token.Register(() => my_cancel(signal));
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            int n = my_query(this, bytes, bytes.Length, kind, signal, out int names);
            token.ThrowIfCancellationRequested();
            Count = NativeCatalog.Check(n);
            NameCount = names;
            return this;
        }
        catch { Dispose(); throw; }
        finally { my_release_signal(signal); }
    }

    private string ReadString(ref int at, int size)
    {
        int length = BitConverter.ToInt32(buffer, at);
        at += sizeof(int);
        if (length < 0 || length > size - at) { throw new InvalidDataException(); }
        string value = Encoding.UTF8.GetString(buffer, at, length);
        at += length;
        return value;
    }
    private void ReadPage(int start)
    {
        int take = Math.Min(page.Length, Count - start);
        int size = NativeCatalog.Check(my_page(this, start, take, buffer, buffer.Length));
        if (size > buffer.Length)
        {
            buffer = new byte[size];
            size = NativeCatalog.Check(my_page(this, start, take, buffer, buffer.Length));
        }
        if (size > buffer.Length) { throw new InvalidDataException(); }
        int at = 0;
        for (int i = 0; i < take; i++)
        {
            string path = ReadString(ref at, size);
            string name = ReadString(ref at, size);
            if (at + sizeof(long) > size) { throw new InvalidDataException(); }
            page[i] = new FileHit(path, new IndexedName(name, BitConverter.ToInt64(buffer, at)));
            at += sizeof(long);
        }
        if (at != size) { throw new InvalidDataException(); }
        first = start;
    }
    public FileHit this[int i]
    {
        get
        {
            if ((uint)i >= Count) { throw new ArgumentOutOfRangeException(nameof(i)); }
            if (first < 0 || i < first || i - first >= page.Length) { ReadPage(i - i % page.Length); }
            return page[i - first];
        }
    }
    public int Locate(string path, int previous)
    {
        if ((uint)previous < Count && this[previous].FullPath == path) { return previous; }
        byte[] bytes = Encoding.UTF8.GetBytes(path);
        int index = my_locate(this, bytes, bytes.Length);
        return index < 0 ? -1 : index;
    }
}
