namespace NTLauncher.Search;

// 数值通过 my_query 传给 Rust，与 SearchEngine/src/query.rs 的 Kind 一一对应。
internal enum SearchKind { All = 0, Folder = 1, Document = 2, Pdf = 3, Image = 4, Video = 5, Audio = 6, Archive = 7 }

// 目录内的每个条目只保存名称和 UTC ticks，符号位表示目录，0 表示时间待补齐。
internal readonly record struct IndexedName(string Name, long Data)
{
    internal IndexedName(string name, bool directory, long ticks) : this(name, directory ? ticks | long.MinValue : ticks) { }
    internal bool IsDirectory => Data < 0;
    internal long Ticks => Data & long.MaxValue;
}

internal sealed class SearchFolder(string path, IndexedName[] entries)
{
    public string Path { get; } = System.IO.Path.TrimEndingDirectorySeparator(path);
    public IndexedName[] Entries { get; } = entries;
}
internal readonly record struct FileHit(string Folder, IndexedName Entry)
{
    public string FullPath => Path.Combine(Folder, Entry.Name);
}

// 以同目录的 64 个相邻条目为一个位图，只有命中的块进入结果集。
// 分段各自写入，广泛命中时也不产生百万个行对象或数十 MB 的扩容副本。
internal sealed class MatchPages(int count)
{
    internal sealed class Part
    {
        private readonly record struct Block(long First, ulong Bits, int Before);
        private readonly List<Block[]> chunks = [];
        private int blocks;
        internal int Count { get; private set; }
        internal void Add(long first, ulong bits)
        {
            if (bits == 0) { return; }
            int i = blocks++;
            if ((i & 255) == 0) { chunks.Add(new Block[256]); }
            chunks[i >> 8][i & 255] = new Block(first, bits, Count);
            Count += System.Numerics.BitOperations.PopCount(bits);
        }
        private Block At(int n) => chunks[n >> 8][n & 255];
        internal ulong Mask(long id, ref int cursor)
        {
            while (cursor < blocks && At(cursor).First < id) { cursor++; }
            return cursor < blocks && At(cursor).First == id ? At(cursor).Bits : 0;
        }
        internal long Item(int row)
        {
            int lo = 0, hi = blocks;
            while (lo + 1 < hi)
            {
                int mid = (lo + hi) >> 1;
                if (At(mid).Before <= row) { lo = mid; }
                else { hi = mid; }
            }
            var block = At(lo);
            ulong mask = block.Bits;
            for (int i = row - block.Before; i > 0; i--) { mask &= mask - 1; }
            return block.First + System.Numerics.BitOperations.TrailingZeroCount(mask);
        }
        internal int Find(long id)
        {
            int lo = 0, hi = blocks;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                var block = At(mid);
                if (id < block.First) { hi = mid; }
                else if (id - block.First >= 64) { lo = mid + 1; }
                else
                {
                    ulong bit = 1UL << (int)(id - block.First);
                    return (block.Bits & bit) == 0 ? -1 :
                        block.Before + System.Numerics.BitOperations.PopCount(block.Bits & (bit - 1));
                }
            }
            return -1;
        }
    }

    internal Part[] Parts { get; } = Enumerable.Range(0, count).Select(_ => new Part()).ToArray();
    internal int Count { get; private set; }
    internal void Complete() => Count = Parts.Sum(part => part.Count);
    internal int Find(long id)
    {
        int before = 0;
        foreach (var part in Parts)
        {
            int row = part.Find(id);
            if (row >= 0) { return before + row; }
            before += part.Count;
        }
        return -1;
    }
    internal long this[int i]
    {
        get
        {
            foreach (var part in Parts)
            {
                if (i < part.Count) { return part.Item(i); }
                i -= part.Count;
            }
            throw new ArgumentOutOfRangeException(nameof(i));
        }
    }
}

// 只存行号，所有结果复用发起查询时的不可变目录快照。滚动时才组装要显示的路径。
internal interface ISearchRows : IDisposable
{
    int NameCount { get; }
    int Count { get; }
    FileHit this[int index] { get; }
    int Locate(string path, int previous);
}

internal sealed class SearchRows(SearchFolder[] folders, MatchPages names, MatchPages? paths = null) : ISearchRows
{
    public void Dispose() { }
    public int NameCount => names.Count;
    public int Count => names.Count + (paths?.Count ?? 0);
    public FileHit this[int index]
    {
        get
        {
            long id = index < names.Count ? names[index] : paths![index - names.Count];
            var folder = folders[(int)(id >> 32)];
            return new FileHit(folder.Path, folder.Entries[(int)id]);
        }
    }

    public int Locate(string path, int previous)
    {
        if ((uint)previous < Count && this[previous].FullPath == path) { return previous; }
        string? folder = Path.GetDirectoryName(path);
        string name = Path.GetFileName(path);
        int group = Array.FindIndex(folders, f => f.Path == folder);
        if (group < 0) { return -1; }
        int entry = Array.FindIndex(folders[group].Entries, item => item.Name == name);
        if (entry < 0) { return -1; }
        long id = ((long)group << 32) | (uint)entry;
        int index = names.Find(id);
        if (index >= 0) { return index; }
        int pathIndex = paths?.Find(id) ?? -1;
        return pathIndex < 0 ? -1 : NameCount + pathIndex;
    }
}

internal sealed class FileQuery
{
    private readonly SearchKind kind;
    private readonly Term[] terms;
    private readonly bool explicitPath;
    private readonly record struct Term(string Text, StringComparison Comparison, int Slash, bool Extension)
    {
        public static Term Parse(string text)
        {
            // 中文无需大小写折叠；中英文混合、扩展字符等仍按 Windows 常用的不区分大小写匹配。
            bool han = text.All(c => c is >= '\u4e00' and <= '\u9fff');
            int slash = text.LastIndexOf('\\');
            bool extension = text.StartsWith("*.", StringComparison.Ordinal) && slash == -1;
            return new Term(extension ? text[1..] : text,
                han ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase, slash, extension);
        }
    }

    public FileQuery(string input, SearchKind filter)
    {
        kind = filter;
        terms = input.Trim().Replace('/', '\\').Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(Term.Parse).ToArray();
        explicitPath = terms.Any(t => t.Slash >= 0 || t.Text.Contains(':'));
    }

    private bool Include(IndexedName entry)
    {
        if (kind == SearchKind.All) { return true; }
        if (kind == SearchKind.Folder) { return entry.IsDirectory; }
        if (entry.IsDirectory) { return false; }
        ReadOnlySpan<char> ext = Path.GetExtension(entry.Name.AsSpan());
        return kind switch
        {
            SearchKind.Pdf => ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase),
            SearchKind.Document => InList(ext, ".doc|.docx|.xls|.xlsx|.ppt|.pptx|.pdf|.txt|.rtf|.md|.csv|.odt|.wps"),
            SearchKind.Image => InList(ext, ".jpg|.jpeg|.bmp|.png|.gif|.webp|.tif|.tiff|.heic|.svg|.avif|.ico"),
            SearchKind.Video => IsVideo(ext),
            SearchKind.Audio => IsAudio(ext),
            SearchKind.Archive => IsArchive(entry.Name, ext),
            _ => false
        };
    }

    internal static bool IsVideo(ReadOnlySpan<char> ext) => InList(ext,
        ".mp4|.mkv|.mov|.avi|.webm|.wmv|.flv|.m4v|.mpg|.mpeg|.m2v|.ts|.mts|.m2ts|.3gp|.3g2|.rm|.rmvb|.asf|.vob|.ogv|.f4v|.mxf|.divx");

    internal static bool IsAudio(ReadOnlySpan<char> ext) => InList(ext,
        ".mp3|.wav|.flac|.aac|.m4a|.ogg|.wma|.opus|.ape|.aiff|.aif|.alac|.ac3|.dts|.amr|.mid|.midi|.mka|.oga|.m4b|.wv|.au|.mp2|.caf|.dsf|.dff|.aifc|.m4r|.tta|.weba");

    internal static bool IsArchive(ReadOnlySpan<char> name, ReadOnlySpan<char> ext)
    {
        // .tar.gz 等用最后一段即可识别。分卷必须有明确的压缩格式，避免把普通 .001 文件收进来。
        if (ext.Length == 4 && !ext[1..].ContainsAnyExceptInRange('0', '9'))
        {
            return InList(Path.GetExtension(name[..^ext.Length]), ".7z|.zip|.rar");
        }
        return InList(ext, ".zip|.7z|.rar|.tar|.gz|.tgz|.bz2|.tbz|.tbz2|.xz|.txz|.zst|.tzst|.lz|.lzma|.lz4|.cab|.arj|.ace|.zipx|.z|.lzh|.lha|.cpio|.bz|.tlz");
    }

    private static bool InList(ReadOnlySpan<char> value, ReadOnlySpan<char> list)
    {
        if (value.Length < 2) { return false; }
        while (!list.IsEmpty)
        {
            int end = list.IndexOf('|');
            if (end < 0) { return value.Equals(list, StringComparison.OrdinalIgnoreCase); }
            if (value.Equals(list[..end], StringComparison.OrdinalIgnoreCase)) { return true; }
            list = list[(end + 1)..];
        }
        return false;
    }

    private bool NameMatches(string name)
    {
        foreach (ref readonly var term in terms.AsSpan())
        {
            if (term.Extension ? !name.EndsWith(term.Text, term.Comparison) : !name.Contains(term.Text, term.Comparison))
            {
                return false;
            }
        }
        return true;
    }

    // 每个目录只匹配一次公共前缀。显式跨目录分隔符的词可在父目录末尾和文件名开头衔接。
    private bool PrepareFolder(string folder, Span<bool> found)
    {
        bool useful = false;
        for (int i = 0; i < terms.Length; i++)
        {
            ref readonly var term = ref terms[i];
            found[i] = !term.Extension && folder.Contains(term.Text, term.Comparison);
            if (found[i]) { useful = true; }
            else if (term.Slash >= 0)
            {
                if (!folder.AsSpan().EndsWith(term.Text.AsSpan(0, term.Slash + 1), term.Comparison)) { return false; }
                useful = true;
            }
        }
        return useful;
    }

    private bool PathMatches(string name, ReadOnlySpan<bool> found)
    {
        for (int i = 0; i < terms.Length; i++)
        {
            if (found[i]) { continue; }
            ref readonly var t = ref terms[i];
            if (t.Slash >= 0)
            {
                if (!name.AsSpan().StartsWith(t.Text.AsSpan(t.Slash + 1), t.Comparison)) { return false; }
            }
            else if (t.Extension ? !name.EndsWith(t.Text, t.Comparison) : !name.Contains(t.Text, t.Comparison))
            {
                return false;
            }
        }
        return true;
    }

    public SearchRows Run(SearchFolder[] snapshot, CancellationToken cancellation, Action<SearchRows>? first = null)
    {
        // 固定目录分段，线程完成顺序不影响行序。限制并行度给截图和录屏留出余量。
        int parts = snapshot.Length < 512 ? 1 : Math.Clamp(Environment.ProcessorCount / 3, 1, 4);
        var options = new ParallelOptions { MaxDegreeOfParallelism = parts, CancellationToken = cancellation };
        MatchPages Match(MatchPages? byName)
        {
            bool byPath = byName != null;
            var pages = new MatchPages(parts);
            void Scan(int p)
            {
                var found = new bool[terms.Length];
                var output = pages.Parts[p];
                int cursor = 0;
                int limit = snapshot.Length * (p + 1) / parts;
                for (int g = snapshot.Length * p / parts; g < limit; g++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var folder = snapshot[g];
                    if (byPath)
                    {
                        var prefix = explicitPath && !Path.EndsInDirectorySeparator(folder.Path) ? folder.Path + '\\' : folder.Path;
                        if (!PrepareFolder(prefix, found)) { continue; }
                    }
                    var items = folder.Entries;
                    // 若目录本身已匹配全部查询词，按位排除首轮名称结果，无需重新比较目录里的每个文件名。
                    // 空搜索显示全部内容时直接填充命中位图，后台刷新不再逐项匹配数百万个名字。
                    bool entire = kind == SearchKind.All && (terms.Length == 0 ||
                        byPath && found.AsSpan().IndexOf(false) < 0);
                    for (int start = 0; start < items.Length; start += 64)
                    {
                        if ((start & 1023) == 0) { cancellation.ThrowIfCancellationRequested(); }
                        int end = Math.Min(start + 64, items.Length);
                        long id = ((long)g << 32) | (uint)start;
                        ulong named = byName != null && !explicitPath ? byName.Parts[p].Mask(id, ref cursor) : 0;
                        if (entire)
                        {
                            output.Add(id, (ulong.MaxValue >> (64 - (end - start))) & ~named);
                            continue;
                        }
                        ulong hits = 0;
                        for (int i = start; i < end; i++)
                        {
                            ref readonly var item = ref items[i];
                            // 两轮按互斥条件收录，保留不同目录的同名项和硬链接别名。
                            bool hit = byPath ? (named & (1UL << (i - start))) == 0 && PathMatches(item.Name, found) :
                                NameMatches(item.Name);
                            if (hit && Include(item)) { hits |= 1UL << (i - start); }
                        }
                        output.Add(id, hits);
                    }
                }
            }
            if (parts == 1) { Scan(0); }
            else { Parallel.For(0, parts, options, Scan); }
            pages.Complete();
            return pages;
        }
        var names = explicitPath ? new MatchPages(0) : Match(null);
        if (terms.Length == 0) { return new SearchRows(snapshot, names); }
        if (names.Count > 0) { first?.Invoke(new SearchRows(snapshot, names)); }
        return new SearchRows(snapshot, names, Match(names));
    }
}
