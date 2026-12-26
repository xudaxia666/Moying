using System.Diagnostics;
using System.Globalization;
using NTLauncher.Search;

namespace NativeSearch;

internal static class Program
{
    internal record Case(string Text, string Everything, SearchKind Kind = SearchKind.All);
    internal static readonly Case[] Cases = [
        new("合同","path:合同"),new("*.pdf","*.pdf"),new("node_modules","path:node_modules"),
        new("a","path:a"),new("Moying","path:Moying"),new("zzqxyzk44133","path:zzqxyzk44133"),
        new(@"\src\",@"path:\src\"),new("合同 .pdf","path:合同 path:.pdf")
    ];
    internal static void Check(bool ok, string error)
    {
        if (!ok) { throw new InvalidDataException(error); }
    }
    [STAThread]
    static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            if (args is ["selftest"]) { SelfTest(); return 0; }
            string work = Path.GetFullPath(args[1]);
            if (!Path.GetFileName(work).StartsWith("MoyingRust-", StringComparison.Ordinal) ||
                Directory.GetParent(work)?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
                (File.GetAttributes(work) & FileAttributes.ReparsePoint) != 0) { throw new InvalidDataException("临时目录不匹配"); }
            int loops = args.Length >= 3 && int.TryParse(args[2], out int n) ? Math.Clamp(n, 2, 100) : 16;
            switch (args[0])
            {
                case "prepare": Snapshot.Prepare(work, args[2]); break;
                case "verify": Verify(work); break;
                case "managed": Bench(work, new Managed(), loops); break;
                case "native": Bench(work, new Native(), loops); break;
                case "everything": Everything.Run(work, loops); break;
                case "native-window": SearchWindow.Run(work, new Native()); break;
                case "managed-window": SearchWindow.Run(work, new Managed()); break;
                case "native-ui": Everything.CompareWindow(work, loops, "native"); break;
                case "managed-ui": Everything.CompareWindow(work, loops, "managed"); break;
                default: return 2;
            }
            return 0;
        }
        catch (Exception e)
        {
            // 真实索引可能含个人文件名，拒绝把底层路径和异常消息输出到报告。
            Console.Error.WriteLine($"FAILED {e.GetType().Name} 0x{e.HResult:X8} {e.StackTrace?.Split('\n').FirstOrDefault()}");
            if (e is InvalidDataException) { Console.Error.WriteLine(e.Message); }
            return 1;
        }
    }
    internal static double Median(List<double> times)
    {
        var order = times.Order().ToArray();
        return (order[order.Length / 2] + order[(order.Length - 1) / 2]) / 2;
    }
    internal static string Timing(List<double> times) =>
        $"{Median(times):F2}/{times.Order().ElementAt((int)Math.Ceiling(times.Count * .95) - 1):F2}";
    internal static (double Working, double Private) Memory(Process p)
    {
        p.Refresh();
        return (p.WorkingSet64 / 1048576d, p.PrivateMemorySize64 / 1048576d);
    }
    internal static void Report(Process p, string label)
    {
        var sample = Memory(p);
        Console.WriteLine($"{label} ws={sample.Working:F1} private={sample.Private:F1} peak={p.PeakWorkingSet64 / 1048576d:F1} MiB");
    }

    internal static void Load(string work, IEngine engine)
    {
        int count = Snapshot.Load(work, engine.Set);
        if (engine is Managed managed) { managed.Freeze(); }
        engine.Search("", SearchKind.All);
        Check(engine.Count == count, "缓存行数不符");
    }
    private static long Consume(IEngine engine, FileHit[] page)
    {
        int n = engine.Read(0, page);
        long acc = 0;
        for (int i = 0; i < n; i++) { acc += page[i].Entry.Name.Length + page[i].Folder.Length + (page[i].Entry.Ticks & 255); }
        return acc + n;
    }

    private static void Bench(string work, IEngine engine, int loops)
    {
        using var owner = engine;
        using var process = Process.GetCurrentProcess();
        var page = new FileHit[64];
        Console.WriteLine($"engine={engine.GetType().Name} net={Environment.Version} cores={Environment.ProcessorCount} rounds={loops}");
        Report(process, "base");
        var t = Stopwatch.StartNew();
        Load(work, engine);
        long checksum = Consume(engine, page);
        Console.WriteLine($"rows={engine.Count} loadMs={t.Elapsed.TotalMilliseconds:F2}");
        Report(process, "loaded");
        // 只在独立进程预热前清理一次反序列化垃圾，正式查询、刷新期间不干预 GC。
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Report(process, "retained");
        var times = Cases.Select(_ => new List<double>()).ToArray();
        var counts = new int[Cases.Length];
        var names = new int[Cases.Length];
        var ws = new List<double>();
        var priv = new List<double>();
        var order = Schedule(loops);
        foreach (var (k, measure) in order)
        {
            var c = Cases[k];
            t.Restart();
            engine.Search(c.Text, c.Kind);
            checksum += Consume(engine, page);
            double ms = t.Elapsed.TotalMilliseconds;
            if (measure)
            {
                times[k].Add(ms);
                var sample = Memory(process);
                ws.Add(sample.Working); priv.Add(sample.Private);
            }
            counts[k] = engine.Count; names[k] = engine.Names;
        }
        for (int i = 0; i < Cases.Length; i++)
        {
            Console.WriteLine($"q{i} name={names[i]} total={counts[i]} median/p95={Timing(times[i])}");
        }
        Console.WriteLine($"warm ws={Median(ws):F1} private={Median(priv):F1} all={Timing(times.SelectMany(v => v).ToList())} check={checksum}");
        Report(process, "warmEnd");
        Refresh(work, engine, process);
    }

    internal static IEnumerable<(int Index, bool Timed)> Schedule(int loops, bool namesOnly = false)
    {
        int[] order = Enumerable.Range(0, Cases.Length).Where(i => !namesOnly || !Cases[i].Text.Contains('\\')).ToArray();
        var random = new Random(1218);
        int last = -1;
        for (int n = -3; n < loops; n++)
        {
            random.Shuffle(order);
            if (order[0] == last) { (order[0], order[1]) = (order[1], order[0]); }
            foreach (int i in order) { yield return (i, n >= 0); last = i; }
        }
    }

    private static void Refresh(string work, IEngine engine, Process process)
    {
        // 按同一顺序在临时内存中模拟一处修改，排除真实磁盘枚举的随机延迟。
        List<(int Id, SearchFolder[] Chunk, int Offset)> sample = [];
        Snapshot.Load(work, (id, buf, length) =>
        {
            if (sample.Count >= 6 || id % 173 != 0) { return; }
            var chunk = Snapshot.Decode(buf, length);
            int g = Array.FindIndex(chunk, f => f.Entries.Length is >= 2 and <= 50);
            if (g >= 0) { sample.Add((id, chunk, g)); }
        });
        Check(sample.Count > 0, "无合适的刷新样本");
        var times = new List<double>();
        var ws = new List<double>(); var priv = new List<double>();
        var page = new FileHit[64];
        long check = 0;
        engine.Search("", SearchKind.All);
        int total = engine.Count;
        for (int r = 0; r < 64; r++)
        {
            var (id, chunk, g) = sample[r % sample.Count];
            var before = chunk[g];
            var entries = before.Entries.ToArray();
            entries[0] = new IndexedName(entries[0].Name, entries[0].Data ^ 1);
            chunk[g] = new SearchFolder(before.Path, entries);
            long t = Stopwatch.GetTimestamp();
            engine.Update(id, chunk, g);
            engine.Search("", SearchKind.All);
            check += Consume(engine, page);
            var elapsed = Stopwatch.GetElapsedTime(t);
            Check(engine.Count == total, "刷新后总数不一致");
            times.Add(elapsed.TotalMilliseconds);
            var m = Memory(process); ws.Add(m.Working); priv.Add(m.Private);
            Thread.Sleep(Math.Max(0, 250 - (int)elapsed.TotalMilliseconds));
        }
        Console.WriteLine($"refresh n={times.Count} median/p95={Timing(times)} ws={Median(ws):F1} private={Median(priv):F1} check={check}");
        Report(process, "refreshEnd");
    }

    private static void Compare(Managed managed, Native native, Case c)
    {
        managed.Search(c.Text, c.Kind);
        native.Search(c.Text, c.Kind);
        Check(managed.Count == native.Count && managed.Names == native.Names,
            $"query {c.Text} count managed={managed.Names}/{managed.Count} rust={native.Names}/{native.Count}");
        var ids = new ulong[32768];
        for (int i = 0; i < managed.Count;)
        {
            int n = native.Ids(i, ids);
            Check(n > 0, "提前结束");
            for (int k = 0; k < n; k++)
            {
                var folder = managed.Folders[(int)(ids[k] >> 32)];
                if (managed.At(i + k) != new FileHit(folder.Path, folder.Entries[(int)ids[k]]))
                {
                    throw new InvalidDataException($"结果顺序不符 row={i + k}");
                }
            }
            i += n;
        }
        Console.WriteLine($"PASS kind={c.Kind} query={c.Text} names={managed.Names} total={managed.Count}");
        if (!c.Text.Contains('\\') && !c.Text.Contains(':'))
        {
            native.NamesOnly = true;
            native.Search(c.Text, c.Kind);
            Check(native.Count == managed.Names && native.Count == native.Names, "名称查询范围不一致");
            native.NamesOnly = false;
        }
    }
    private static void Verify(string work)
    {
        using var a = new Managed(); using var b = new Native();
        Load(work, a); Load(work, b);
        var page = new FileHit[256];
        for (int i = 0; i < a.Count;)
        {
            int n = b.Read(i, page);
            Check(n > 0, "读取分页失败");
            for (int j = 0; j < n; j++)
            {
                if (a.At(i + j) != page[j]) { throw new InvalidDataException($"名称、路径、时间或类型差异 row={i + j}"); }
            }
            i += n;
        }
        Console.WriteLine($"PASS roundtrip {a.Count}");
        foreach (var c in Cases.Concat(Extra())) { Compare(a, b, c); }
    }
    private static Case[] Extra() => [new("","",SearchKind.Folder),new("","",SearchKind.Document),
        new("","",SearchKind.Pdf),new("","",SearchKind.Image),new("","",SearchKind.Video),
        new("","",SearchKind.Audio),new("","",SearchKind.Archive),new("c:/windows",""),new("D:/",""),
        new("src *.cs",""),new("a","",SearchKind.Image),new("*.TXT",""),new("目录",""),new("É","")];
    private static void SelfTest()
    {
        using var a = new Managed(); using var b = new Native();
        var folders = new SearchFolder[]{
            new(@"C:\",[new("江南aZ",true,55),new("AbC.合同.pdf",false,6)]),
            new(@"C:\江南aZ",Enumerable.Range(0,135).Select(x=>new IndexedName($"文件{x}.TXT",false,x)).ToArray()),
            new(@"C:\空",[]),new(@"D:\src\合同",[new("Moying🚀.JPG",false,5),new("Été.pdf",false,9)])};
        var buf = Snapshot.Encode(folders);
        a.Set(0, buf, buf.Length); a.Freeze(); b.Set(0, buf, buf.Length);
        foreach (var c in Cases.Concat(Extra()).Append(new Case(@"江南az\文件1", "")).Append(new Case("", ""))) { Compare(a, b, c); }
        var items = new FileHit[256]; Check(b.Read(0, items) == 139 && items[0].Entry.Name == "江南aZ", "混合大小写丢失");
        try { b.Set(0, buf, buf.Length - 1); throw new InvalidOperationException(); }
        catch (InvalidDataException) { Check(b.Count == 139 && b.Read(138, items) == 1, "失败时不能破坏旧数据"); }
        var overlapping = Snapshot.Encode([new SearchFolder(@"C:\", [new("sample.x.x.x", false, 3)])]);
        b.Set(0, overlapping, overlapping.Length);
        b.Search("*.x.x", SearchKind.All);
        Check(b.Count == 1, "重叠后缀匹配失败");
        b.Search("*.", SearchKind.All);
        Check(b.Count == 0, "后缀必须位于末尾");
        var next = Snapshot.Encode([new SearchFolder(@"C:\", [new("changed", false, 2)])]);
        b.Set(0, next, next.Length); b.Search("changed", SearchKind.All);
        Check(b.Count == 1 && b.Read(0, items) == 1 && items[0].Entry.Ticks == 2, "替换块失败");
        Console.WriteLine("PASS block rollback, replacement and paging");
    }
}
