using System.Text;

namespace NTLauncher.Search;

internal sealed partial class SearchStorage
{
    private static byte[] NativeHeader(SearchVolume volume, SearchOptions options) =>
        Encoding.UTF8.GetBytes(string.Join('\0', volume.Root, volume.Id, Scope(options)));

    public JournalPoint Read(SearchVolume volume, SearchOptions options, NativeCatalog index,
        Func<string, bool> allow, CancellationToken token)
    {
        string file = Cache(volume);
        if (!File.Exists(file)) { return default; }
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
        return index.Load(stream, NativeHeader(volume, options), allow, token);
    }
    public void Write(SearchVolume volume, SearchOptions options, NativeCatalog index, JournalPoint journal, CancellationToken token)
    {
        AtomicWrite(Cache(volume), stream =>
            index.Save(stream, NativeHeader(volume, options), journal, token), false, token);
    }
}
