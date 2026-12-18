using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NTLauncher.Search;

// 只有 x64 安装附带兼容的原生库时才启用。兼容路径继续使用原有托管引擎。
internal sealed class NativeCatalog : SafeHandleZeroOrMinusOneIsInvalid
{
    internal const string Dll = "moying_search.dll";
    private static readonly Lazy<bool> available = new(CheckEngine);
    private enum ScanOperation { Begin = 1, Prune = 2, Clear = 3 }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Allow(nint path, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Stopped();
    [DllImport(Dll)] private static extern nint my_store();
    [DllImport(Dll)] private static extern void my_release(nint store);
    [DllImport(Dll)] private static extern int my_stats(NativeCatalog store, out long version);
    [DllImport(Dll)] private static extern int my_put(NativeCatalog store, byte[] bytes, int length);
    [DllImport(Dll)] private static extern int my_children(NativeCatalog store, byte[] path, int len, [Out] byte[]? bytes, int cap);
    [DllImport(Dll)] private static extern int my_drop_tree(NativeCatalog store, byte[] path, int length);
    [DllImport(Dll)] private static extern int my_scan(NativeCatalog store, ScanOperation op);
    [DllImport(Dll)] private static extern int my_load(NativeCatalog store, SafeFileHandle file, byte[] meta, int len,
        Allow allow, Stopped stopped, out ulong id, out long next);
    [DllImport(Dll)] private static extern int my_save(NativeCatalog store, SafeFileHandle file, byte[] meta, int len,
        ulong id, long next, Stopped stopped);

    internal static bool Available => available.Value;
    private static bool CheckEngine()
    {
        if (!Environment.Is64BitProcess) { return false; }
        try
        {
            // 只接受程序所在目录的 DLL，避免工作目录里同名文件接管搜索。
            var path = Path.Combine(Path.GetDirectoryName(typeof(NativeCatalog).Assembly.Location)!, Dll);
            if (!NativeLibrary.TryLoad(path, out var library)) { return false; }
            string[] exports = ["my_store", "my_release", "my_stats", "my_put", "my_children", "my_drop_tree", "my_scan",
                "my_load", "my_save", "my_create", "my_destroy", "my_capture", "my_signal", "my_cancel",
                "my_release_signal", "my_query", "my_page", "my_locate"];
            if (exports.Any(name => !NativeLibrary.TryGetExport(library, name, out _)) ||
                !NativeLibrary.TryGetExport(library, "my_abi", out var version) ||
                Marshal.GetDelegateForFunctionPointer<VersionFunction>(version)() != 0x4d590201)
            {
                NativeLibrary.Free(library);
                return false;
            }
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeCatalog).Assembly, (name, _, _) => name == Dll ? library : 0);
                return true;
            }
            catch (InvalidOperationException)
            {
                NativeLibrary.Free(library);
                return false;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return false;
        }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint VersionFunction();

    private readonly MemoryStream pending = new();
    private readonly object encoder = new();
    public NativeCatalog() : base(true)
    {
        if (!Available) { throw new DllNotFoundException(); }
        SetHandle(my_store());
        if (IsInvalid) { throw new InvalidOperationException("无法创建文件索引"); }
    }
    protected override bool ReleaseHandle() { my_release(handle); return true; }

    internal static int Check(int rc)
    {
        if (rc < 0) { throw new InvalidDataException("原生索引操作失败（" + rc + "）"); }
        return rc;
    }
    public long Count => Check(my_stats(this, out _));
    public long Revision
    {
        get { Check(my_stats(this, out long n)); return n; }
    }
    public void BeginScan() => Check(my_scan(this, ScanOperation.Begin));
    public void Prune() => Check(my_scan(this, ScanOperation.Prune));
    public void Clear() => Check(my_scan(this, ScanOperation.Clear));
    public void Put(SearchFolder folder)
    {
        // NTFS 初次建库会并行枚举。只串行复用单目录传输缓冲，不在托管端保留整卷副本。
        lock (encoder)
        {
            pending.SetLength(0);
            using (var writer = new BinaryWriter(pending, Encoding.UTF8, true))
            {
                writer.Write(1);
                writer.Write(folder.Path);
                writer.Write(folder.Entries.Length);
                foreach (ref readonly var e in folder.Entries.AsSpan()) { writer.Write(e.Name); writer.Write(e.Data); }
            }
            Check(my_put(this, pending.GetBuffer(), checked((int)pending.Length)));
            if (pending.Capacity > 4 * 1024 * 1024) { pending.SetLength(0); pending.Capacity = 0; }
        }
    }
    public void Drop(string root)
    {
        byte[] path = Encoding.UTF8.GetBytes(root);
        Check(my_drop_tree(this, path, path.Length));
    }
    public bool Contains(string folder)
    {
        byte[] path = Encoding.UTF8.GetBytes(folder);
        return Check(my_children(this, path, path.Length, null, 0)) != 0;
    }
    public string[]? Children(string folder)
    {
        byte[] path = Encoding.UTF8.GetBytes(folder);
        var buffer = new byte[1024];
        int size = Check(my_children(this, path, path.Length, buffer, buffer.Length));
        if (size == 0) { return null; }
        if (size > buffer.Length)
        {
            buffer = new byte[size];
            size = Check(my_children(this, path, path.Length, buffer, buffer.Length));
            if (size > buffer.Length) { throw new InvalidDataException(); }
        }
        var names = new List<string>();
        for (int p = 1; p < size;)
        {
            int len = BitConverter.ToInt32(buffer, p);
            p += sizeof(int);
            names.Add(Encoding.UTF8.GetString(buffer, p, len));
            p += len;
        }
        return names.ToArray();
    }

    public JournalPoint Load(FileStream stream, byte[] meta, Func<string, bool> canRead, CancellationToken token)
    {
        int Verify(nint data, int length)
        {
            // 不让托管异常穿越 ABI。访问检查异常须中止整个缓存读取，不得默认放行。
            try
            {
                if (token.IsCancellationRequested) { return -1; }
                return canRead(Marshal.PtrToStringUTF8(data, length)!) ? 1 : 0;
            }
            catch (Exception) { return -1; }
        }
        int result = my_load(this, stream.SafeFileHandle, meta, meta.Length, Verify,
            () => token.IsCancellationRequested ? 1 : 0, out ulong id, out long next);
        token.ThrowIfCancellationRequested();
        Check(result);
        return new(id, next);
    }
    public void Save(FileStream stream, byte[] meta, JournalPoint point, CancellationToken token)
    {
        int result = my_save(this, stream.SafeFileHandle, meta, meta.Length, point.Id, point.Next,
            () => token.IsCancellationRequested ? 1 : 0);
        token.ThrowIfCancellationRequested();
        if (result < 0) { throw new IOException("原生索引保存失败"); }
    }
}
